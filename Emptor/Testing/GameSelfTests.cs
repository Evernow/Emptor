using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Ipc;
using Emptor.Planning;
using Emptor.Pricing;

namespace Emptor.Testing;

/// <summary>
/// Self-tests that need the running plugin: game data, the IPC surface,
/// Universalis, and (only when allowed) real travel and small real purchases.
/// Tests run off the framework thread; anything touching game state goes
/// through <see cref="Game{T}"/>.
/// </summary>
public static class GameSelfTests
{
    private static Configuration Config => Plugin.Instance.Configuration;

    public static IEnumerable<SelfTest> All()
        => GameDataTests().Concat(IpcTests()).Concat(LootGoblinTests()).Concat(OnlineTests()).Concat(InGameTests()).Concat(SpendingTests());

    /// <summary>Every test: pure logic first, then game-facing.</summary>
    public static IEnumerable<SelfTest> Everything() => PureSelfTests.All().Concat(All());

    private static Task<T> Game<T>(Func<T> f) => Plugin.Framework.RunOnFrameworkThread(f);

    private static Task Game(Action a) => Plugin.Framework.RunOnFrameworkThread(a);

    private static SelfTest T(string area, string name, TestKind kind, Func<TestContext, Task> body, int timeoutSeconds = 30, string description = "",
        bool alsoMoves = false, IReadOnlyList<string>? parts = null)
        => new()
        {
            Area = area, Name = name, Kind = kind, Body = body, Timeout = TimeSpan.FromSeconds(timeoutSeconds), Description = description, AlsoMoves = alsoMoves,
            Parts = parts ?? Array.Empty<string>(),
        };

    /// <summary>The tour's part for what rides along at the boards: unique-item and LootGoblin checks, and the API buy.</summary>
    public const string TourChecksPart = "Board checks and API buy";

    /// <summary>The tour's parts: one per city board, then the checks that ride along.</summary>
    public static IReadOnlyList<string> TourParts => MarketCities.All.Select(c => c.Display).Append(TourChecksPart).ToList();

    private static List<string> SampleNames => Config.SelfTestItems.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();

    private static async Task<List<uint>> SampleIds(TestContext ctx)
    {
        var ids = await Game(() => SampleNames.Select(ItemResolver.ResolveExact).Where(id => id != 0).ToList());
        if (ids.Count == 0)
            ctx.Skip("No self-test sample item resolves; check the list in the Self-test tab.");
        return ids;
    }

    private static async Task RequireLoggedIn(TestContext ctx)
    {
        if (!await Game(() => Plugin.ClientState.IsLoggedIn && Worlds.CurrentWorld() is not null))
            ctx.Skip("Not logged in.");
    }

    private static string CallIpc(string gate, string arg) => Plugin.PluginInterface.GetIpcSubscriber<string, string>(gate).InvokeFunc(arg);

    private static Task<string> IpcGame(string gate, string arg) => Game(() => CallIpc(gate, arg));

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    /// <summary>The spend check's message: reads right as a pass or a fail.</summary>
    public static string SpentText(long spent, long cap) => string.Create(CultureInfo.InvariantCulture, $"spent {spent:N0} gil, limit {cap:N0}");

    private static string Str(JsonElement e, string prop) => e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    // ---- game data ------------------------------------------------------------------

    private static IEnumerable<SelfTest> GameDataTests()
    {
        const string A = "Game data";

        yield return T(A, "Sample items resolve and are marketable", TestKind.Offline, async ctx =>
        {
            var bad = await Game(() => SampleNames.Where(n =>
            {
                var id = ItemResolver.ResolveExact(n);
                return id == 0 || !ItemResolver.IsMarketable(id);
            }).ToList());
            ctx.Check(SampleNames.Count > 0, $"{SampleNames.Count} sample item(s) to test");
            ctx.Check(bad.Count == 0, $"unmarketable sample items: {TestContext.Names(bad)}");
        });

        yield return T(A, "Aetheryte positions load (Limsa, Ul'dah, Tuliyollal)", TestKind.Offline, async ctx =>
        {
            var counts = await Game(() => new[] { 129u, 131u, 1185u }.Select(t => (t, n: Aetherytes.InTerritory(t).Count)).ToList());
            foreach (var (t, n) in counts)
                ctx.Check(n > 0, $"territory {t}: {n} aetheryte(s) or shard(s) with a position");
            ctx.Note(string.Join(", ", counts.Select(c => $"{c.t}: {c.n}")));
        });

        yield return T(A, "Return to start: records where you are and lists the ways back", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (desc, kind, ways) = await Game(() =>
            {
                var a = StartAnchors.Capture();
                var w = StartAnchors.Options(a, StartAnchors.SettingsFor(null), fromHere: false);
                return (a.Describe(), a.Kind, w.Select(x => $"{x.Tier}: {x.Label}").ToList());
            });
            ctx.Note($"You are at: {desc} ({kind}).");
            foreach (var w in ways)
                ctx.Note(w);
            if (kind == StartKind.NoTeleport)
                ctx.Skip("You can't teleport out of here, so a trip wouldn't start.");
            ctx.Check(ways.Count > 0, $"{ways.Count} way(s) back from here");
        }, description: "Read-only. Check the ward, plot or room it shows matches the game's own address.");

        yield return T(A, "Item names round-trip through the item sheet", TestKind.Offline, async ctx =>
        {
            foreach (var n in SampleNames)
            {
                var back = await Game(() => ItemResolver.GetName(ItemResolver.ResolveExact(n)));
                ctx.Check(string.Equals(back, n, StringComparison.OrdinalIgnoreCase), $"{n} round-trips (came back as {back})");
            }
        });

        yield return T(A, "Partial name search finds items", TestKind.Offline, async ctx =>
        {
            var hits = await Game(() => ItemResolver.Search("Shard", 20));
            ctx.Check(hits.Count >= 6, $"searching \"Shard\" found {hits.Count} (6 or more expected)");
        });

        yield return T(A, "Untradeable items are recognised", TestKind.Offline, async ctx =>
        {
            ctx.Check(!await Game(() => ItemResolver.IsMarketable(1)), "Gil (item 1) is unmarketable");
            ctx.Equal(0u, await Game(() => ItemResolver.ResolveExact("No Such Item Name 12345")), "unknown name");
        });

        yield return T(A, "Unique items are recognised", TestKind.Offline, async ctx =>
        {
            var (uniques, shardUnique, stacks, held) = await Game(() =>
            {
                var u = ItemResolver.UniqueMarketable();
                return (u, ItemResolver.IsUnique(2), u.Where(id => Inventory.StackSize(id) != 1).ToList(),
                        Plugin.ClientState.IsLoggedIn ? u.Count(id => Inventory.Held(id) > 0) : 0);
            });
            ctx.Check(uniques.Count > 0, $"{uniques.Count} marketable unique item(s) (none would mean the item sheet's IsUnique column moved)");
            ctx.Check(!shardUnique, "Fire Shard isn't unique");
            ctx.Check(stacks.Count == 0, $"unique items that stack (their listings wouldn't be single units): {TestContext.Names(stacks)}");
            ctx.Note($"{uniques.Count} marketable unique items; you hold {held} of them.");
        });

        yield return T(A, "List parser matches real item names", TestKind.Offline, async ctx =>
        {
            var names = SampleNames.Take(4).ToList();
            var text = string.Join('\n', names.Select((n, i) => i % 2 == 0 ? $"{i + 2}x {n}" : $"{n} x{i + 2}"));
            var r = await Game(() => ListParser.Parse(text, GameItemLookup.Instance));
            ctx.Equal(names.Count, r.Count(MatchStatus.Matched), "matched lines");
            var amb = await Game(() => GameItemLookup.Instance.ByName("Shard"));
            ctx.Check(amb.Status is MatchStatus.Ambiguous, $"\"Shard\" matches as {amb.Status} (Ambiguous expected)");
        });

        yield return T(A, "Home, current world and regions are known", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (home, cur, dcs, travel, planWorlds) = await Game(() =>
            {
                var h = Worlds.HomeWorld()!;
                return (h, Worlds.CurrentWorld()!, Worlds.ReachableDatacenters(h), Worlds.TravelRegionIds(h), Worlds.PlanWorlds());
            });
            ctx.Note($"home {home.Name} ({home.DcName}, {home.RegionName}), now on {cur.Name}");
            ctx.Check(dcs.Contains(home.DcName), "home DC is reachable");
            ctx.Check(travel.Contains(home.RegionId), "home region is a travel region");
            ctx.Check(planWorlds.ContainsKey(home.Id), "home world is plannable");
            ctx.Check(await Game(() => Worlds.IsReachable(home)), "home world is reachable");
        });

        yield return T(A, "Worlds show their real data centre", TestKind.Offline, async ctx =>
        {
            var (named, worlds, dcRegion) = await Game(() =>
            {
                var n = new[] { "Balmung", "Behemoth", "Lich", "Gilgamesh" }.Select(Worlds.Resolve).ToList();
                var r = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.WorldDCGroupType>()
                    .Where(d => d.Region.RowId != 0)
                    .GroupBy(d => d.Name.ExtractText()).ToDictionary(g => g.Key, g => g.First().Region.RowId);
                return (n, Worlds.AllPublic().ToList(), r);
            });
            var expected = new[] { "Crystal", "Primal", "Light", "Aether" };
            for (var i = 0; i < expected.Length; i++)
                ctx.Equal(expected[i], named[i]?.DcName, $"{new[] { "Balmung", "Behemoth", "Lich", "Gilgamesh" }[i]}'s data centre");
            var wrong = worlds.Where(w => !dcRegion.TryGetValue(w.DcName, out var region) || region != w.RegionId)
                .Select(w => $"{w.Name} ({w.DcName}, {w.RegionName})").Take(5).ToList();
            ctx.Check(wrong.Count == 0, $"data centres outside their world's region: {TestContext.Names(wrong)}");
            ctx.Check(worlds.Select(w => w.DcName).Distinct().Count() > 4, "more than one data centre per region");
            ctx.Note($"{worlds.Count} public worlds on {worlds.Select(w => w.DcName).Distinct().Count()} data centres");
        });

        yield return T(A, "Cheapest board from here", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (options, last, more, start) = await Game(() =>
            {
                var prices = Aetherytes.PriceList(includeDiscounted: true);
                var timings = LearnedTimings.Current();
                return (BoardPicker.Options(prices), BoardPicker.Pick(false, timings), BoardPicker.Pick(true, timings),
                    BoardPicker.StartBoardNow(null, timings));
            });
            ctx.Check(options.Count > 0, "at least one attuned city board");
            ctx.Check(last is not null && more is not null, "a board is chosen");
            ctx.Check(BoardChooser.Gateways.Contains(more!.Option.AetheryteId) || more.Gil < options.Where(o => BoardChooser.Gateways.Contains(o.AetheryteId)).Select(o => o.TeleportGil ?? long.MaxValue).DefaultIfEmpty(long.MaxValue).Min(),
                "with hops to follow, a non-gateway board only when it is cheaper in total");
            ctx.Note($"last stop: {last!.Reason}; more hops: {more.Reason}");
            ctx.Note($"first board: at a board {start.AtBoard}, teleport {start.Teleport}, aethernet {start.Aethernet}, world-change city {start.Gateway}");
        });

        yield return T(A, "The log file receives lines", TestKind.Offline, async ctx =>
        {
            var file = Emptor.Logging.EmptorLog.CurrentFile;
            if (file is null) ctx.Skip("The log writer has no file yet (waiting for writer.lock?).");
            var marker = $"self-test marker {Guid.NewGuid():N}";
            Emptor.Logging.EmptorLog.Info(marker);
            var seen = await ctx.WaitUntil(() => Task.FromResult(
                Emptor.Logging.LogFiles.ReadGzipText(Emptor.Logging.EmptorLog.CurrentFile ?? file!).Contains(marker, StringComparison.Ordinal)),
                TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(1));
            ctx.Check(seen, "the line reached today's file within 12 s");
            ctx.Check(System.IO.Path.GetFileName(file!).StartsWith($"emptor-{DateTime.Now:yyyy-MM-dd}", StringComparison.Ordinal)
                      || DateTime.Now.TimeOfDay < TimeSpan.FromMinutes(1), "named for today");
        });

        yield return T(A, "Every region the game allows has data centres", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var missing = await Game(() =>
            {
                var home = Worlds.HomeWorld()!;
                return RegionRules.GameAllowed(home.RegionId).Where(r => Worlds.DatacentersInRegion(r).Count == 0).Select(RegionRules.NameOf).ToList();
            });
            ctx.Check(missing.Count == 0, $"regions with no data centres: {TestContext.Names(missing)}");
        });

        yield return T(A, "Configured travel regions are valid", TestKind.Offline, ctx =>
        {
            var bad = Config.TravelRegions.Where(r => RegionRules.IdOf(r) == 0).ToList();
            ctx.Check(bad.Count == 0, $"unknown region names in settings: {TestContext.Names(bad)}");
            return Task.CompletedTask;
        });

        yield return T(A, "Market cities resolve by key and name", TestKind.Offline, ctx =>
        {
            ctx.Equal(8, MarketCities.All.Count, "cities");
            foreach (var c in MarketCities.All)
            {
                ctx.Equal(c.Key, MarketCities.Resolve(c.Key)?.Key, $"key {c.Key}");
                ctx.Equal(c.Key, MarketCities.Resolve(c.Display)?.Key, $"name {c.Display}");
            }
            ctx.Check(MarketCities.Resolve("Atlantis") is null, "an unknown city doesn't resolve");
            return Task.CompletedTask;
        });

        yield return T(A, "Aetheryte lookup for returning to the start zone", TestKind.Offline, async ctx =>
        {
            ctx.Check(await Game(() => TripRunner.AetheryteFor(0)) is null, "territory 0 has no aetheryte");
            var here = await Game(() => (GameState.TerritoryId, TripRunner.AetheryteFor(GameState.TerritoryId)));
            ctx.Note(here.Item2 is null ? $"Zone {here.TerritoryId} has no aetheryte (housing, instance, …)." : $"Zone {here.TerritoryId} → \"{here.Item2}\"");
        });

        yield return T(A, "Game state reads", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (gil, block, territory) = await Game(() => (GameState.GetGil(), GameState.GetBlockReason(), GameState.TerritoryId));
            ctx.Check(gil >= 0, "gil");
            ctx.Check(territory != 0, "territory");
            ctx.Note($"{gil:N0} gil; block: {block ?? "none"}");
        });

        yield return T(A, "Inventory counts, stack sizes and bag space", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var ids = await SampleIds(ctx);
            var (counts, free, shardStack, crystalSlots) = await Game(() => (
                ids.Select(id => Inventory.Count(id)).ToList(),
                Inventory.FreeBagSlots(),
                Inventory.StackSize(2),
                Inventory.SlotsNeeded(2, false, 50_000)));
            ctx.Check(counts.All(c => c >= 0), "counts are zero or more");
            ctx.Check(free is >= 0 and <= 140, $"free slots {free} (0-140)");
            ctx.Check(shardStack >= 999, $"Fire Shard stack size {shardStack} (999 or more)");
            ctx.Equal(0, crystalSlots, "crystals need no bag slots");
            ctx.Note($"{free} free bag slots");
        });

        yield return T(A, "Human timing stays in range", TestKind.Offline, ctx =>
        {
            var fns = new (string, Func<TimeSpan>)[]
            {
                ("Stall", HumanTiming.Stall), ("OrientAfterOpen", HumanTiming.OrientAfterOpen), ("ReachForRow", HumanTiming.ReachForRow),
                ("ReadConfirmPrompt", HumanTiming.ReadConfirmPrompt), ("BetweenPurchases", HumanTiming.BetweenPurchases),
                ("BetweenItems", HumanTiming.BetweenItems), ("BetweenTripLegs", HumanTiming.BetweenTripLegs),
                ("ScanListings", () => HumanTiming.ScanListings(10)),
            };
            foreach (var (name, f) in fns)
                for (var i = 0; i < 200; i++)
                {
                    var v = f();
                    ctx.Check(v > TimeSpan.Zero && v < TimeSpan.FromSeconds(60), $"{name} gave {v.TotalMilliseconds:0} ms (0-60 s)");
                }
            return Task.CompletedTask;
        });

        yield return T(A, "Typing model produces sane keystroke gaps", TestKind.Offline, ctx =>
        {
            var m = new TypingModel();
            ctx.Check(m.Initiation() > TimeSpan.Zero, "initiation");
            var text = "Darksteel Ore";
            for (var i = 1; i < text.Length; i++)
            {
                var gap = m.NextInterval(text[i - 1], text[i]);
                ctx.Check(gap > TimeSpan.Zero && gap < TimeSpan.FromSeconds(5), $"gap {gap.TotalMilliseconds:0} ms (0-5 s)");
            }
            return Task.CompletedTask;
        });

        yield return T(A, "Allagan Tools counts the bags as Emptor does", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (!await Game(AllaganToolsCheck.Available))
                ctx.Skip("Allagan Tools isn't loaded or initialized.");
            var rows = await Game(() => Inventory.BagItemIds().Select(id => (
                Id: id,
                Ours: Inventory.InBags(id),
                Theirs: Inventory.Bags.Select(b => AllaganToolsCheck.Count(id, (int)b)).ToList())).ToList());
            if (rows.Count == 0)
                ctx.Skip("The bags are empty.");
            foreach (var r in rows)
            {
                var name = await Game(() => ItemResolver.GetName(r.Id));
                var theirs = r.Theirs.All(n => n is not null) ? r.Theirs.Sum(n => (long)n!.Value) : (long?)null;
                ctx.Check(theirs == r.Ours, $"{name}: Allagan Tools counts {theirs?.ToString(CultureInfo.InvariantCulture) ?? "nothing (no answer)"} in the bags, Emptor {r.Ours}");
            }
            ctx.Note($"{rows.Count} item(s) in the bags compared");
        }, 60, "Every item with a stack in the four bags: Allagan Tools' count in Inventory1-4 equals Emptor's own. Proves the purchase "
               + "check's IPC wiring without buying anything; skipped when Allagan Tools isn't there.");

        yield return T(A, "Helper plugins (Lifestream, MappingTheRealm or vnavmesh)", TestKind.Offline, async ctx =>
        {
            var (li, nav) = await Game(() => (Lifestream.Available, Navigation.Available));
            if (!li) ctx.Warn("Lifestream is not loaded: travel to boards and other worlds won't work.");
            if (!nav) ctx.Warn("Neither MappingTheRealm nor vnavmesh is loaded: Emptor can't walk to a nearby board.");
            else ctx.Note($"Walking with {await Game(() => Navigation.Name)}.");
        });

        yield return T(A, "Market board locator", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var d = await Game(() => MarketBoardLocator.FindNearest(200) is { } b ? MarketBoardLocator.DistanceTo(b) : null);
            ctx.Note(d is null ? "No board within 200 y." : $"Nearest board {d:0} y away.");
        });

        yield return T(A, "Universalis listing replies parse (multi and single item)", TestKind.Offline, ctx =>
        {
            const string multi = """
                {"itemIDs":[2,5111],"items":{
                  "2":{"itemID":2,"regularSaleVelocity":120.5,"nqSaleVelocity":120.5,"hqSaleVelocity":0,
                       "listings":[{"lastReviewTime":1764849600,"pricePerUnit":45,"quantity":999,"worldID":63,"worldName":"Gilgamesh","hq":false,"listingID":"a"},
                                   {"lastReviewTime":1764849600,"pricePerUnit":0,"quantity":5,"worldID":63,"hq":false}]},
                  "5111":{"itemID":5111,"listings":[{"lastReviewTime":1764849600000,"pricePerUnit":300,"quantity":12,"worldID":40,"hq":true}]}}}
                """;
            var m = UniversalisClient.ParseListings(JsonDocument.Parse(multi).RootElement);
            ctx.Equal(2, m.Count, "items");
            ctx.Equal(1, m[2].Listings.Count, "zero-price listing dropped");
            ctx.Equal(1764849600000L, m[2].Listings[0].LastReviewUnixMs, "seconds become ms");
            ctx.Equal(1764849600000L, m[5111].Listings[0].LastReviewUnixMs, "ms stay ms");
            ctx.Check(m[5111].Listings[0].Hq, "HQ flag");
            ctx.Equal<double?>(120.5, m[2].SaleVelocity, "velocity");
            const string single = """{"itemID":5,"listings":[{"lastReviewTime":1,"pricePerUnit":7,"quantity":3,"worldID":21,"hq":false}]}""";
            var s = UniversalisClient.ParseListings(JsonDocument.Parse(single).RootElement);
            ctx.Equal(7L, s[5].Listings[0].UnitPrice, "single-item reply");
            // One world: Universalis puts worldID on the item (or the reply), not on each listing.
            const string oneWorld = """{"itemIDs":[2,3],"worldID":65,"items":{"2":{"itemID":2,"worldID":65,"listings":[{"lastReviewTime":1,"pricePerUnit":41,"quantity":101,"hq":false}]},"3":{"itemID":3,"listings":[{"lastReviewTime":1,"pricePerUnit":60,"quantity":5,"hq":false}]}}}""";
            var w = UniversalisClient.ParseListings(JsonDocument.Parse(oneWorld).RootElement);
            ctx.Equal(65u, w[2].Listings.Single().WorldId, "one-world reply: the item's world");
            ctx.Equal(65u, w[3].Listings.Single().WorldId, "one-world reply: the reply's world");
            const string oneWorldSingle = """{"itemID":5,"worldID":65,"listings":[{"lastReviewTime":1,"pricePerUnit":7,"quantity":3,"hq":false}]}""";
            ctx.Equal(65u, UniversalisClient.ParseListings(JsonDocument.Parse(oneWorldSingle).RootElement)[5].Listings.Single().WorldId, "one-world single-item reply");
            return Task.CompletedTask;
        });

        yield return T(A, "Trip end-location names", TestKind.Offline, ctx =>
        {
            ctx.Equal(TripEndLocation.StartLocation, Emptor.Ipc.EmptorIpc.ParseEnd("startLocation"), "startLocation");
            ctx.Equal(TripEndLocation.FreeCompany, Emptor.Ipc.EmptorIpc.ParseEnd("fc"), "fc");
            ctx.Equal(TripEndLocation.Home, Emptor.Ipc.EmptorIpc.ParseEnd("home"), "home");
            ctx.Equal(TripPreset.FewestStops, Emptor.Ipc.EmptorIpc.ParsePreset("fewest-stops"), "fewest-stops");
            ctx.Check(Emptor.Ipc.EmptorIpc.ParseEnd("moon") is null, "unknown end");
            return Task.CompletedTask;
        });
    }

    // ---- IPC contract ------------------------------------------------------------------

    private static IEnumerable<SelfTest> IpcTests()
    {
        const string A = "IPC";

        yield return T(A, "ApiVersion is this build's", TestKind.Offline, async ctx =>
            ctx.Equal(EmptorApi.Current, await Game(() => Plugin.PluginInterface.GetIpcSubscriber<int>("Emptor.ApiVersion").InvokeFunc()), "version"));

        yield return T(A, "IsBusy answers", TestKind.Offline, async ctx =>
        {
            var busy = await Game(() => Plugin.PluginInterface.GetIpcSubscriber<bool>("Emptor.IsBusy").InvokeFunc());
            if (busy) ctx.Warn("An order or trip is running.");
        });

        yield return T(A, "GetCities lists 8 cities", TestKind.Offline, async ctx =>
        {
            var s = await Game(() => Plugin.PluginInterface.GetIpcSubscriber<string>("Emptor.GetCities").InvokeFunc());
            var arr = Json(s);
            ctx.Equal(8, arr.GetArrayLength(), "cities");
            foreach (var c in arr.EnumerateArray())
                ctx.Check(Str(c, "key").Length > 0 && Str(c, "display").Length > 0 && Str(c, "route").Length > 0, "city fields");
        });

        yield return T(A, "GetReachableWorlds includes home and the v0.2.14.0 fields", TestKind.Offline, async ctx =>
        {
            // The v0.2.14.0 reply: homeWorld, currentWorld, region, datacenters[{datacenter, region, worlds[]}]. No per-world flags.
            await RequireLoggedIn(ctx);
            var s = await Game(() => Plugin.PluginInterface.GetIpcSubscriber<string>("Emptor.GetReachableWorlds").InvokeFunc());
            var e = Json(s);
            ctx.Check(!e.TryGetProperty("error", out var err), $"error field: {(err.ValueKind == JsonValueKind.Undefined ? "none" : err.ToString())}");
            string Field(JsonElement o, string name, string where)
            {
                var ok = o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0;
                ctx.Check(ok, $"{where}.{name} is a non-empty string");
                return ok ? v.GetString()! : string.Empty;
            }
            var home = Field(e, "homeWorld", "reply");
            Field(e, "currentWorld", "reply");
            var region = Field(e, "region", "reply");
            var top = e.EnumerateObject().Select(p => p.Name).Where(n => n is not ("homeWorld" or "currentWorld" or "region" or "datacenters")).ToList();
            ctx.Check(top.Count == 0, $"fields beyond v0.2.14.0: {TestContext.Names(top)}");
            ctx.Check(e.TryGetProperty("datacenters", out var dcs) && dcs.ValueKind == JsonValueKind.Array && dcs.GetArrayLength() > 0,
                "reply.datacenters is a non-empty list");
            var homeDcs = new List<string>();
            foreach (var d in dcs.EnumerateArray())
            {
                var dc = Field(d, "datacenter", "datacenters[]");
                Field(d, "region", dc);
                var extra = d.EnumerateObject().Select(p => p.Name).Where(n => n is not ("datacenter" or "region" or "worlds")).ToList();
                ctx.Check(extra.Count == 0, $"{dc}: fields beyond v0.2.14.0: {TestContext.Names(extra)}");
                ctx.Check(d.TryGetProperty("worlds", out var ws) && ws.ValueKind == JsonValueKind.Array
                          && ws.EnumerateArray().All(w => w.ValueKind == JsonValueKind.String), $"{dc}.worlds is a list of names");
                if (ws.ValueKind == JsonValueKind.Array && ws.EnumerateArray().Any(w => w.GetString() == home))
                {
                    homeDcs.Add(dc);
                    ctx.Equal(region, Str(d, "region"), $"{dc}: the home data centre is in the home region");
                }
            }
            ctx.Equal(1, homeDcs.Count, $"data centres listing the home world {home}");
        });

        foreach (var (name, json, expect) in new[]
                 {
                     ("bad JSON", "{not json", "Invalid request JSON"),
                     ("no items", "{\"items\":[]}", "no items"),
                     ("unknown city", "{\"city\":\"Atlantis\",\"items\":[{\"itemId\":2,\"quantity\":1,\"maxUnitPrice\":1}]}", "Unknown city"),
                     ("unknown world", "{\"world\":\"NoSuchWorld\",\"items\":[{\"itemId\":2,\"quantity\":1,\"maxUnitPrice\":1}]}", "Unknown world"),
                     ("unknown item", "{\"items\":[{\"itemName\":\"No Such Item 12345\",\"quantity\":1,\"maxUnitPrice\":1}]}", "Could not resolve"),
                     ("untradeable item", "{\"items\":[{\"itemId\":1,\"quantity\":1,\"maxUnitPrice\":1}]}", "not marketable"),
                     ("negative numbers", "{\"items\":[{\"itemId\":2,\"quantity\":-1,\"maxUnitPrice\":1}]}", ">= 0"),
                 })
        {
            yield return T(A, $"SubmitOrder rejects {name}", TestKind.Offline, async ctx =>
            {
                var e = Json(await IpcGame("Emptor.SubmitOrder", json));
                ctx.Equal("rejected", Str(e, "state"), "state");
                ctx.Check(!e.TryGetProperty("orderId", out _), "a rejection has no orderId");
                ctx.Check(Str(e, "message").Contains(expect, StringComparison.OrdinalIgnoreCase), $"message: {Str(e, "message")} (contains \"{expect}\")");
            });
        }

        yield return T(A, "SubmitOrder orders keep the v0.2.14.0 world rule", TestKind.Offline, async ctx =>
        {
            const string items = "\"items\":[{\"itemId\":2,\"quantity\":1,\"maxUnitPrice\":1}]";
            var (plain, r1) = await Game(() => EmptorIpc.ReadOrder("{" + items + "}"));
            var (tagged, r2) = await Game(() => EmptorIpc.ReadOrder("{\"apiVersion\":6,\"v5WorldRule\":false,\"cheapestBoard\":true,\"moreHopsAfter\":true," + items + "}"));
            ctx.Check(r1 is null && r2 is null, $"rejection: {r1 ?? r2 ?? "none"}");
            ctx.Check(plain?.V5WorldRule == true, "a SubmitOrder order uses the old world rule");
            ctx.Check(tagged?.V5WorldRule == true, "no JSON field switches a SubmitOrder order to the game's regions");
            ctx.Check(plain?.CheapestBoard == false && tagged?.CheapestBoard == false && tagged?.MoreHopsAfter == false,
                "SubmitOrder without a city keeps \"/li mb\"; the trip-only board chooser can't be switched on from JSON");
        });

        yield return T(A, "SubmitOrder world reach keeps the v0.2.14.0 rule and text", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (outside, newOnly) = await Game(() =>
            {
                var h = Worlds.HomeWorld()!;
                var game = RegionRules.GameAllowed(h.RegionId);
                var old = RegionRules.V5Allowed(h.RegionId);
                var all = Worlds.AllPublic();
                return (all.FirstOrDefault(w => !game.Contains(w.RegionId)), all.FirstOrDefault(w => game.Contains(w.RegionId) && !old.Contains(w.RegionId)));
            });
            foreach (var w in new[] { outside, newOnly }.Where(w => w is not null))
            {
                var e = Json(await IpcGame("Emptor.SubmitOrder",
                    JsonSerializer.Serialize(new { world = w!.Name, items = new[] { new { itemId = 2, quantity = 1, maxUnitPrice = 1 } } })));
                ctx.Equal("rejected", Str(e, "state"), $"{w.Name}: state");
                ctx.Equal($"World '{w.Name}' ({w.DcName}) is not reachable \u2014 data-centre travel only reaches your "
                    + "home region's data centres and Materia. See Emptor.GetReachableWorlds.", Str(e, "message"), $"{w.Name}: text");
            }
            if (newOnly is null) ctx.Note("No region here that only trips reach.");
        });

        yield return T(A, "GetReachableWorlds and the reachable price scope are the v0.2.14.0 lists", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (home, dcs, locs, publicDcs) = await Game(() =>
            {
                var h = Worlds.HomeWorld()!;
                Plugin.Instance.Prices.ResolveScope(PriceScope.Reachable, null, out _, out _, out var l, out _, legacy: true);
                var reply = Plugin.PluginInterface.GetIpcSubscriber<string>("Emptor.GetReachableWorlds").InvokeFunc();
                return (h, reply, l, Worlds.AllPublic().Select(w => w.DcName).ToHashSet(StringComparer.OrdinalIgnoreCase));
            });
            var e = Json(dcs);
            var expectDcs = (home.RegionId == RegionRules.Oceania
                    ? Worlds.DatacentersInRegion(RegionRules.Oceania)
                    : Worlds.DatacentersInRegion(home.RegionId).Concat(Worlds.DatacentersInRegion(RegionRules.Oceania)))
                .Where(publicDcs.Contains).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d).ToList();
            var list = e.GetProperty("datacenters").EnumerateArray().ToList();
            var got = list.Select(d => Str(d, "datacenter")).OrderBy(d => d).ToList();
            ctx.Check(got.SequenceEqual(expectDcs), $"datacenters: {string.Join(", ", got)}; want {string.Join(", ", expectDcs)}");
            ctx.Equal("homeWorld,currentWorld,region,datacenters", string.Join(",", e.EnumerateObject().Select(p => p.Name)), "reply fields");
            ctx.Check(list.All(d => string.Join(",", d.EnumerateObject().Select(p => p.Name)) == "datacenter,region,worlds"), "data-centre fields");
            var expect = home.RegionId == RegionRules.Oceania ? new[] { "Oceania" } : new[] { home.RegionName, "Oceania" };
            ctx.Check(locs.SequenceEqual(expect), $"LookupPrices reachable: {string.Join(", ", locs)}");
        });

        yield return T(A, "GetOrder / CancelOrder with an unknown id", TestKind.Offline, async ctx =>
        {
            ctx.Equal("rejected", Str(Json(await IpcGame("Emptor.GetOrder", "nope")), "state"), "GetOrder");
            ctx.Check(!await Game(() => Plugin.PluginInterface.GetIpcSubscriber<string, bool>("Emptor.CancelOrder").InvokeFunc("nope")), "CancelOrder");
        });

        yield return T(A, "LookupPrices validation errors", TestKind.Offline, async ctx =>
        {
            ctx.Check(Str(Json(await IpcGame("Emptor.LookupPrices", "{oops")), "error").StartsWith("Invalid JSON"), "bad JSON");
            ctx.Equal("No items.", Str(Json(await IpcGame("Emptor.LookupPrices", "{\"items\":[]}")), "error"), "no items");
            ctx.Check(Str(Json(await IpcGame("Emptor.LookupPrices", "{\"items\":[{\"itemId\":1}]}")), "error").Contains("not a marketable"), "untradeable");
        });

        yield return T(A, "ParseList reads text and {\"text\": …}", TestKind.Offline, async ctx =>
        {
            var names = SampleNames.Take(2).ToList();
            var text = string.Join('\n', names.Select(n => $"3x {n}"));
            var a = Json(await IpcGame("Emptor.ParseList", text));
            ctx.Equal(names.Count, a.GetProperty("items").GetArrayLength(), "items (raw)");
            var b = Json(await IpcGame("Emptor.ParseList", JsonSerializer.Serialize(new { text })));
            ctx.Equal(names.Count, b.GetProperty("items").GetArrayLength(), "items (json)");
        });

        foreach (var (name, json, expect) in new[]
                 {
                     ("no items", "{\"items\":[]}", "no items"),
                     ("an unknown preset", "{\"preset\":\"warp\",\"items\":[{\"itemId\":2,\"quantity\":1}]}", "Unknown preset"),
                     ("an unknown end location", "{\"endLocation\":\"moon\",\"items\":[{\"itemId\":2,\"quantity\":1}]}", "Unknown endLocation"),
                     ("an unknown excluded world", "{\"excludeWorlds\":[\"NoSuchWorld\"],\"items\":[{\"itemId\":2,\"quantity\":1}]}", "Unknown world"),
                     ("an unknown region", "{\"regions\":[\"Moon\"],\"items\":[{\"itemId\":2,\"quantity\":1}]}", "Unknown region"),
                     ("an untradeable item", "{\"items\":[{\"itemId\":1,\"quantity\":1}]}", "not marketable"),
                 })
        {
            yield return T(A, $"PlanTrip rejects {name}", TestKind.Offline, async ctx =>
            {
                var e = Json(await IpcGame("Emptor.PlanTrip", json));
                ctx.Equal("rejected", Str(e, "state"), "state");
                ctx.Check(Str(e, "message").Contains(expect, StringComparison.OrdinalIgnoreCase), $"message: {Str(e, "message")} (contains \"{expect}\")");
            });
        }

        yield return T(A, "Trip gates with unknown ids", TestKind.Offline, async ctx =>
        {
            ctx.Equal("rejected", Str(Json(await IpcGame("Emptor.SubmitTrip", "{\"planId\":\"nope\"}")), "state"), "SubmitTrip");
            ctx.Equal("rejected", Str(Json(await IpcGame("Emptor.GetTrip", "nope")), "state"), "GetTrip");
            foreach (var recent in await Game(() => Plugin.Instance.Trips.Recent.Select(t => t.TripId).ToList()))
            {
                var g = Json(await IpcGame("Emptor.GetTrip", recent));
                var finished = Str(g, "state") is "completed" or "failed" or "cancelled";
                var hasLeft = g.TryGetProperty("remainingSeconds", out _);
                var hasEta = g.TryGetProperty("etaUtc", out var eta);
                ctx.Check(!finished || (!hasLeft && !hasEta), "a finished trip has no time left");
                ctx.Check(hasLeft == hasEta, "remainingSeconds and etaUtc come together");
                ctx.Check(g.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.Array, "GetTrip has a missing array");
                foreach (var m in missing.EnumerateArray())
                {
                    ctx.Check(m.TryGetProperty("itemId", out var id) && id.TryGetUInt32(out _), "missing.itemId");
                    ctx.Check(Str(m, "name").Length > 0 && Str(m, "reason").Length > 0, "missing.name and reason");
                    ctx.Check(m.GetProperty("wanted").GetInt32() > m.GetProperty("bought").GetInt32(), "wanted > bought");
                    LgString(ctx, m, "cheapestSeenWorld", "missing");
                }
                if (finished)
                    foreach (var it in g.GetProperty("items").EnumerateArray())
                        if (it.GetProperty("bought").GetInt32() < it.GetProperty("toBuy").GetInt32())
                            ctx.Check(Str(it, "missingReason").Length > 0, "a short item has its missingReason");
                if (hasEta)
                    ctx.Check(DateTime.TryParse(eta.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out _), "etaUtc is ISO 8601");
                var lines = g.GetProperty("log").EnumerateArray().Select(l => l.GetString() ?? string.Empty)
                    .Select(l => l.Length > 10 ? l[10..] : l).ToList();
                if (finished && lines.Count < 40)
                    ctx.Equal(1, lines.Count(l => l.StartsWith($"Trip {Str(g, "state")}: ", StringComparison.Ordinal)), "one trip-end line");
                foreach (var leg in g.GetProperty("legs").EnumerateArray().Where(l => Str(l, "state") is "done" or "failed"))
                {
                    var world = Str(leg, "world");
                    var legs = g.GetProperty("legs").EnumerateArray().Count(l => Str(l, "world") == world && Str(l, "state") is "done" or "failed");
                    ctx.Check(lines.Count(l => l.StartsWith($"{world}: Done", StringComparison.Ordinal) || l.StartsWith($"{world}: Failed", StringComparison.Ordinal)) <= legs,
                        $"one end line per stop on {world}");
                }
            }
            foreach (var g in new[] { "Emptor.CancelTrip", "Emptor.PauseTrip", "Emptor.ResumeTrip" })
                ctx.Check(!await Game(() => Plugin.PluginInterface.GetIpcSubscriber<string, bool>(g).InvokeFunc("nope")), g);
        });
    }

    // ---- Universalis + planning (online) -------------------------------------------------

    private static IEnumerable<SelfTest> OnlineTests()
    {
        const string A = "Universalis";

        yield return T(A, "LookupPrices returns data for sample items", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var ids = await SampleIds(ctx);
            var json = JsonSerializer.Serialize(new { scope = "datacenter", items = ids.Take(5).Select(i => new { itemId = i }) });
            JsonElement e = default;
            var ok = await ctx.WaitUntil(async () =>
            {
                e = Json(await IpcGame("Emptor.LookupPrices", json));
                return !e.TryGetProperty("pending", out _);
            }, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(1));
            ctx.Check(ok, "Universalis answered within 25 s");
            ctx.Check(!e.TryGetProperty("error", out _), $"error field: {(Str(e, "error") is { Length: > 0 } er ? er : "none")}");
            var items = e.GetProperty("items").EnumerateArray().ToList();
            var withData = items.Count(i => i.TryGetProperty("levels", out var l) && l.GetArrayLength() > 0);
            var errors = items.Select(i => Str(i, "error")).Where(s => s.Length > 0).Distinct().ToList();
            if (withData == 0 && UniversalisOutage() is { } down)
            {
                // Universalis's own failure, not Emptor's. Answered OK and still empty: that fails below.
                ctx.Warn($"{down}, price checks didn't run ({string.Join("; ", errors)}).");
                return;
            }
            ctx.Check(withData > 0, $"{withData} sample item(s) with price data");
            ctx.Note($"{withData}/{items.Count} items have data");
        }, 40);

        yield return T(A, "Listings come back for the travel regions", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var ids = await SampleIds(ctx);
            var regions = await Game(() => Worlds.ReachableRegions(Worlds.HomeWorld()!).ToList());
            ListingLookup? r = null;
            var ok = await ctx.WaitUntil(() =>
            {
                r = Plugin.Instance.Listings.Get(ids, regions);
                return Task.FromResult(r.Pending.Count == 0);
            }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
            ctx.Check(ok, "listings arrived within 30 s");
            if (r!.Failed.Count > 0 && UniversalisOutage() is { } down)
            {
                ctx.Warn($"{down}, listing checks didn't run for {r.Failed.Count} item(s).");
                return;
            }
            ctx.Check(r.Failed.Count == 0, $"Universalis errors: {r.Failed.Count} item(s)");
            var allowed = await Game(() => Worlds.ReachableWorlds().Select(w => w.Id).ToHashSet());
            var all = r.Ready.Values.SelectMany(m => m.Listings).ToList();
            ctx.Check(all.Count > 0, $"{all.Count} listing(s)");
            ctx.Check(all.All(l => allowed.Contains(l.WorldId)), "every listing is from a travel-region world");
            ctx.Check(all.All(l => l.UnitPrice > 0 && l.Quantity > 0), "every listing has a price and quantity");
            var stale = all.Count(l => l.LastReviewUnixMs < DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds());
            if (stale > all.Count / 2) ctx.Warn($"{stale}/{all.Count} listings are over 30 days old.");
            ctx.Note($"{all.Count} listings across {all.Select(l => l.WorldId).Distinct().Count()} worlds");
        }, 45);

        yield return T(A, "Planning a sample list makes a sane plan", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var ids = await SampleIds(ctx);
            var req = new TripRequest
            {
                SubtractInventory = false,
                Items = ids.Take(5).Select(id => new TripRequestItem { ItemId = id, Quantity = 20 }).ToList(),
            };
            PlanOutcome? o = null;
            var ok = await ctx.WaitUntil(async () =>
            {
                o = await Game(() => Plugin.Instance.TripPlanner.Plan(req));
                return o.State != PlanOutcomeState.Pending;
            }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
            ctx.Check(ok, "the plan was ready within 30 s");
            ctx.Equal(PlanOutcomeState.Ready, o!.State, $"state ({o.Error})");
            var plan = o.Plan!;
            var (allowed, cur) = await Game(() => (Worlds.ReachableWorlds().Select(w => w.Id).ToHashSet(), Worlds.CurrentWorld()!.Id));
            ctx.Check(plan.Legs.All(l => allowed.Contains(l.World.Id) || l.World.Id == cur), "Legs stay in the travel regions.");
            ctx.Check(plan.Legs.SelectMany(l => l.Items).All(i => i.MaxUnitPrice >= i.HighestUnitPrice), "Ceilings cover the planned prices.");
            ctx.Equal(plan.Legs.Sum(l => l.PlannedGil), plan.TotalGil, "total = sum of legs");
            ctx.Check(plan.Legs.Count == 0 || plan.Legs[0].World.Id == cur || !plan.Legs.Any(l => l.World.Id == cur), "the current world comes first");
            ctx.Note($"{plan.Legs.Count} stop(s), {plan.TotalGil:N0} gil, {plan.Unplannable.Count} unplannable");
        }, 45);

        yield return T(A, "Planning asks for at most one of a unique item", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var (id, name, held) = await Game(() =>
            {
                var u = ItemResolver.UniqueMarketable();
                var pick = u.FirstOrDefault(i => Inventory.Held(i) > 0);
                if (pick == 0) pick = u.FirstOrDefault();
                return (pick, ItemResolver.GetName(pick), pick == 0 ? 0 : Inventory.Held(pick));
            });
            if (id == 0) ctx.Skip("No marketable unique item.");
            var req = new TripRequest
            {
                SubtractInventory = false,
                Items = new()
                {
                    new TripRequestItem { ItemId = id, Quantity = 3 },
                    new TripRequestItem { ItemId = id, Quantity = 2, Quality = QualityFilter.HqOnly },
                },
            };
            PlanOutcome? o = null;
            var ok = await ctx.WaitUntil(async () =>
            {
                o = await Game(() => Plugin.Instance.TripPlanner.Plan(req));
                return o.State != PlanOutcomeState.Pending;
            }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
            ctx.Check(ok, "the plan was ready within 30 s");
            ctx.Equal(PlanOutcomeState.Ready, o!.State, $"state ({o.Error})");
            var want = held > 0 ? 0 : 1;
            ctx.Equal(want, o.Items.Values.Where(p => p.ItemId == id).Sum(p => p.ToBuy), $"{name}: units to buy across both lines");
            var planned = o.Plan!.Legs.SelectMany(l => l.Items).Where(i => i.ItemId == id).Sum(i => i.Quantity);
            ctx.Check(planned <= want, $"{name}: the route plans {planned} unit(s) (at most {want})");
            ctx.Check(o.Plan.Warnings.Any(w => w.Contains("unique", StringComparison.OrdinalIgnoreCase)), "the plan says why the quantity changed");
            ctx.Note($"{name}: held {held}, asked 3 + 2 HQ, buys {want}.");
        }, 45);

        yield return T(A, "PlanTrip over IPC end to end", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var ids = await SampleIds(ctx);
            var json = JsonSerializer.Serialize(new
            {
                subtractInventory = false, preset = "balanced",
                items = ids.Take(3).Select(i => new { itemId = i, quantity = 10 }),
            });
            JsonElement e = default;
            var ok = await ctx.WaitUntil(async () =>
            {
                e = Json(await IpcGame("Emptor.PlanTrip", json));
                return Str(e, "state") != "pending";
            }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
            ctx.Check(ok, "PlanTrip was ready within 30 s");
            ctx.Equal("ready", Str(e, "state"), $"state ({Str(e, "message")})");
            ctx.Check(Str(e, "planId").Length > 0, "planId");
            foreach (var leg in e.GetProperty("legs").EnumerateArray())
            {
                var w = await Game(() => Worlds.Resolve(Str(leg, "world")));
                var old = w is not null && await Game(() => Worlds.IsReachableV5(w));
                if (old)
                {
                    ctx.Check(leg.TryGetProperty("request", out var body) && Str(body, "world") == w!.Name, $"{w!.Name}: a ready SubmitOrder body");
                    ctx.Check(!body.TryGetProperty("apiVersion", out _), "the body has no apiVersion");
                }
                else
                {
                    ctx.Check(!leg.TryGetProperty("request", out _), $"{Str(leg, "world")}: no SubmitOrder body outside its world rule");
                    ctx.Check(Str(leg, "requestNote").Contains("Emptor.SubmitTrip"), $"{Str(leg, "world")}: points to SubmitTrip");
                }
            }
        }, 45);

        yield return T(A, "EstimateTrip over IPC matches the plan", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var ids = await SampleIds(ctx);
            var json = JsonSerializer.Serialize(new
            {
                subtractInventory = false, preset = "balanced",
                items = ids.Take(3).Select(i => new { itemId = i, quantity = 10 }),
            });
            JsonElement e = default;
            var ok = await ctx.WaitUntil(async () =>
            {
                e = Json(await IpcGame("Emptor.EstimateTrip", json));
                return Str(e, "state") != "pending";
            }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
            ctx.Check(ok, "EstimateTrip was ready within 30 s");
            ctx.Equal("ready", Str(e, "state"), $"state ({Str(e, "message")})");
            var est = e.GetProperty("estimate");
            var total = est.GetProperty("totalGil").GetInt64();
            ctx.Equal(total, est.GetProperty("itemsGil").GetInt64() + est.GetProperty("taxGil").GetInt64(), "items + tax = total");
            ctx.Check(est.GetProperty("highGil").GetInt64() >= total, "high estimate is at least the total");
            ctx.Check(est.GetProperty("durationSeconds").GetInt32() > 0 || total == 0, "has a duration");
            ctx.Check(est.TryGetProperty("worldHops", out _) && est.TryGetProperty("crossRegionHops", out _), "worldHops and crossRegionHops");
            ctx.Check(!est.TryGetProperty("sameDatacenterHops", out _) && !est.TryGetProperty("crossDatacenterHops", out _), "no data-centre hop split");

            // Estimating a known plan by id gives the same total.
            var again = Json(await IpcGame("Emptor.EstimateTrip", JsonSerializer.Serialize(new { planId = Str(e, "planId") })));
            ctx.Equal(total, again.GetProperty("estimate").GetProperty("totalGil").GetInt64(), "by planId");
            ctx.Equal("rejected", Str(Json(await IpcGame("Emptor.EstimateTrip", "{\"planId\":\"nope\"}")), "state"), "unknown planId");
            ctx.Note($"~{total:N0} gil, {Str(est, "durationText")}");
        }, 45);
    }

    // ---- LootGoblin compatibility --------------------------------------------------------
    // LootGoblin (github.com/McVaxius/LootGoblin, IPC/EmptorIPC.cs) sends these exact bodies
    // and reads these fields; a non-string where it reads a string makes it throw.

    /// <summary>Timeworn Gargantuaskin Map, one of the maps LootGoblin buys.</summary>
    private const uint LgMap = 46185;

    private static string LgOrder(uint itemId, int gil, string? city = null)
    {
        var items = new[] { new { itemId, maxUnitPrice = gil, quantity = 1, quality = "either", overshoot = "skip" } };
        return city is null
            ? JsonSerializer.Serialize(new { totalGilBudget = gil, items })
            : JsonSerializer.Serialize(new { totalGilBudget = gil, city, items });
    }

    private static void LgString(TestContext ctx, JsonElement e, string prop, string where)
    {
        if (e.TryGetProperty(prop, out var v))
            ctx.Check(v.ValueKind is JsonValueKind.String or JsonValueKind.Null, $"{where}.{prop} is {v.ValueKind} (LootGoblin reads a string or null)");
    }

    private static IEnumerable<SelfTest> LootGoblinTests()
    {
        const string A = "LootGoblin compatibility";

        yield return T(A, "ApiVersion meets LootGoblin's minimums", TestKind.Offline, async ctx =>
        {
            var v = await Game(() => Plugin.PluginInterface.GetIpcSubscriber<int>("Emptor.ApiVersion").InvokeFunc());
            ctx.Check(v >= 5, $"ApiVersion {v}: LootGoblin needs 1 for orders, 4 for cities, 5 for prices.");
        });

        yield return T(A, "ApiVersion 8: order hops leave from the city's World Visit aetheryte", TestKind.Offline, async ctx =>
        {
            var v = await Game(() => Plugin.PluginInterface.GetIpcSubscriber<int>("Emptor.ApiVersion").InvokeFunc());
            ctx.Check(v >= 8, $"ApiVersion {v}: LootGoblin looks for 8 before it leaves world hops to Emptor's orders.");
            ctx.Check(MarketBuyRunner.UsesGatewayDetour(new BuyRequest { World = "Balmung", V5WorldRule = true }),
                "a SubmitOrder world hop walks to the World Visit aetheryte first");
            foreach (var (body, why) in new[] { ("{}", "no world"), ("{\"world\":\"Atlantis\"}", "an unknown world"), ("{", "bad JSON") })
            {
                var e = Json(await IpcGame("Emptor.SubmitTravel", body));
                ctx.Equal("rejected", Str(e, "state"), $"SubmitTravel with {why} is rejected");
                LgString(ctx, e, "message", "SubmitTravel");
                ctx.Check(Str(e, "message").Length > 0 && !e.TryGetProperty("orderId", out _), $"SubmitTravel with {why}: a message and no orderId");
            }
        });

        yield return T(A, "SubmitTravel to another world in this data centre and back", TestKind.MovesCharacter, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (!Config.SelfTestAllowMoves) ctx.Skip("The test changes worlds: allow tests that move your character.");
            if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
            if (!await Game(() => Lifestream.Available)) ctx.Skip("Lifestream is not loaded.");
            var (start, other) = await Game(() =>
            {
                var cur = Worlds.CurrentWorld()!;
                var o = Worlds.AllPublic().Where(w => w.DcName == cur.DcName && w.Id != cur.Id && !WorldCongestion.IsAvoided(w.Id, DateTime.UtcNow))
                    .OrderBy(w => w.Name).FirstOrDefault();
                return (cur, o);
            });
            if (other is null) ctx.Skip("No other world in this data centre that is taking visitors.");
            foreach (var (to, leg) in new[] { (other!, "going"), (start, "returning") })
            {
                var submit = Json(await IpcGame("Emptor.SubmitTravel", JsonSerializer.Serialize(new { world = to.Name, clientRequestId = "selftest-travel" })));
                ctx.Equal("queued", Str(submit, "state"), $"{leg}: SubmitTravel ({Str(submit, "message")})");
                LgString(ctx, submit, "orderId", "SubmitTravel");
                var reply = await AwaitOrder(ctx, Str(submit, "orderId"), TimeSpan.FromMinutes(8));
                ctx.Detail($"GetOrder reply: {reply.GetRawText()}");
                ctx.Equal("completed", Str(reply, "state"), $"{leg} ({Str(reply, "message")}{(reply.TryGetProperty("failureReason", out var f) ? $", {f}" : "")})");
                ctx.Check(!reply.TryGetProperty("failureReason", out _), $"{leg}: no failureReason on a completed hop");
                ctx.Equal(0, reply.GetProperty("items").GetArrayLength(), $"{leg}: items");
                ctx.Spent(reply.GetProperty("totalGilSpent").GetInt64());
                ctx.Equal(to.Id, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), $"{leg}: now on {to.Name}");
            }
        }, 1080);

        yield return T(A, "ApiVersion 7 has GetCheapestPerWorld", TestKind.Offline, async ctx =>
        {
            var v = await Game(() => Plugin.PluginInterface.GetIpcSubscriber<int>("Emptor.ApiVersion").InvokeFunc());
            ctx.Check(v >= 7, $"ApiVersion {v}: LootGoblin looks for 7 before it calls GetCheapestPerWorld.");
            var e = Json(await IpcGame("Emptor.GetCheapestPerWorld", JsonSerializer.Serialize(new { itemId = 1, region = "North-America", perWorld = 3, refresh = true })));
            ctx.Equal("rejected", Str(e, "state"), "an unmarketable item is rejected");
            LgString(ctx, e, "message", "GetCheapestPerWorld");
            ctx.Check(Str(e, "message").Length > 0, "the rejection has a message");
            e = Json(await IpcGame("Emptor.GetCheapestPerWorld", JsonSerializer.Serialize(new { itemId = LgMap, region = "Atlantis", perWorld = 3, refresh = true })));
            ctx.Equal("rejected", Str(e, "state"), "an unknown region is rejected");
        });

        yield return T(A, "GetCities in LootGoblin's shape", TestKind.Offline, async ctx =>
        {
            var arr = Json(await Game(() => Plugin.PluginInterface.GetIpcSubscriber<string>("Emptor.GetCities").InvokeFunc()));
            ctx.Equal(JsonValueKind.Array, arr.ValueKind, "root");
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var uldah = false;
            foreach (var c in arr.EnumerateArray())
            {
                ctx.Equal(JsonValueKind.Object, c.ValueKind, "city entry");
                var key = Str(c, "key").Trim();
                var display = Str(c, "display").Trim();
                ctx.Check(key.Length > 0 && display.Length > 0, "each city has a string key and display");
                LgString(ctx, c, "route", "city");
                var isUldah = key.Equals("uldah", StringComparison.OrdinalIgnoreCase) || display.Equals("Ul'dah", StringComparison.OrdinalIgnoreCase);
                uldah |= isUldah;
                ctx.Check(keys.Add(isUldah ? string.Empty : key), $"city key '{key}' is unique");
            }
            ctx.Check(uldah, "Ul'dah is listed");
        });

        yield return T(A, "SubmitOrder rejects an unmarketable item the way LootGoblin reads it", TestKind.Offline, async ctx =>
        {
            foreach (var city in new[] { null, "kugane" })
            {
                var e = Json(await IpcGame("Emptor.SubmitOrder", LgOrder(1, 1000, city)));
                ctx.Check(Str(e, "orderId").Length == 0, "a rejection has no orderId");
                ctx.Equal("rejected", Str(e, "state"), "state");
                ctx.Check(Str(e, "message").Length > 0, "a string message");
            }
        });

        yield return T(A, "SubmitOrder takes LootGoblin's map order", TestKind.Offline, async ctx =>
        {
            foreach (var city in new[] { null, "kugane" })
            {
                var (req, rejection) = await Game(() => EmptorIpc.ReadOrder(LgOrder(LgMap, 50_000, city)));
                ctx.Check(rejection is null, $"rejection: {rejection ?? "none"}");
                ctx.Check(req!.V5WorldRule, "the old world rule");
                ctx.Equal(city, req.City, "city");
                ctx.Equal(50_000L, req.TotalGilBudget, "budget");
                var i = req.Items.Single();
                ctx.Check(i.ItemId == LgMap && i.Quantity == 1 && i.MaxUnitPrice == 50_000, "item, quantity and price");
                ctx.Equal(OvershootPolicy.Skip, i.Overshoot, "overshoot");
                ctx.Equal(QualityFilter.Either, i.Quality, "quality");
            }
        });

        yield return T(A, "GetOrder and CancelOrder with an unknown id", TestKind.Offline, async ctx =>
        {
            var e = Json(await IpcGame("Emptor.GetOrder", "lootgoblin-unknown"));
            ctx.Equal(JsonValueKind.Object, e.ValueKind, "root");
            ctx.Equal("rejected", Str(e, "state"), "state");
            LgString(ctx, e, "orderId", "GetOrder");
            LgString(ctx, e, "message", "GetOrder");
            if (e.TryGetProperty("items", out var items))
                ctx.Equal(JsonValueKind.Array, items.ValueKind, "items");
            ctx.Check(!await Game(() => Plugin.PluginInterface.GetIpcSubscriber<string, bool>("Emptor.CancelOrder").InvokeFunc("lootgoblin-unknown")), "CancelOrder");
        });

        yield return T(A, "IsBusy answers", TestKind.Offline, async ctx =>
        {
            if (await Game(() => Plugin.PluginInterface.GetIpcSubscriber<bool>("Emptor.IsBusy").InvokeFunc()))
                ctx.Warn("An order or trip is running.");
        });

        yield return T(A, "Timeworn maps are unique and marketable", TestKind.Offline, async ctx =>
        {
            var (unique, marketable) = await Game(() => (ItemResolver.IsUnique(LgMap), ItemResolver.IsMarketable(LgMap)));
            ctx.Check(marketable, "marketable");
            ctx.Check(unique, "unique");
        });

        yield return T(A, "A map only in the saddlebags doesn't stop LootGoblin's order", TestKind.Offline, async ctx =>
        {
            await RequireLoggedIn(ctx);
            // LootGoblin parks a map in the saddlebags, then orders another.
            var parked = await Game(() => ItemResolver.UniqueMarketable()
                .Where(id => ItemResolver.GetName(id).StartsWith("Timeworn", StringComparison.Ordinal))
                .Select(id => (Id: id, Bags: Inventory.Held(id), Saddle: Inventory.InSaddlebags(id)))
                .Where(m => m.Saddle > 0).ToList());
            if (parked.Count == 0) ctx.Skip("No timeworn map in the saddlebags.");
            foreach (var m in parked)
            {
                var name = await Game(() => ItemResolver.GetName(m.Id));
                if (m.Bags > 0)
                {
                    ctx.Equal(0, UniqueRules.Cap(1, m.Bags), $"{name}: also in the bags, so the order stops (UniqueHeld)");
                    continue;
                }
                ctx.Equal(1, UniqueRules.Cap(1, m.Bags), $"{name}: only in the saddlebags, so the order buys one");
                var (req, rejection) = await Game(() => EmptorIpc.ReadOrder(LgOrder(m.Id, 50_000)));
                ctx.Check(rejection is null && req!.Items.Single().Quantity == 1, $"{name}: accepted as one (rejection: {rejection ?? "none"})");
                ctx.Note($"{name}: {m.Saddle} in the saddlebags, none in the bags.");
            }
        });

        yield return T(A, "LookupPrices in LootGoblin's shape, all four scopes", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var home = await Game(() => Worlds.HomeWorld()!);
            foreach (var scope in new[] { "world", "datacenter", "region", "reachable" })
            {
                var body = JsonSerializer.Serialize(new { scope, refresh = false, items = new[] { new { itemId = LgMap } } });
                JsonElement e = default;
                var ready = await ctx.WaitUntil(async () =>
                {
                    e = Json(await IpcGame("Emptor.LookupPrices", body));
                    ctx.Equal(JsonValueKind.Object, e.ValueKind, $"{scope}: root");
                    LgString(ctx, e, "error", scope);
                    ctx.Check(Str(e, "error").Length == 0, $"{scope}: error field: {(Str(e, "error") is { Length: > 0 } er ? er : "none")}");
                    if (!e.TryGetProperty("pending", out var pending))
                        return true;
                    ctx.Equal(JsonValueKind.Array, pending.ValueKind, $"{scope}: pending");
                    var ids = pending.EnumerateArray().Select(p => p.TryGetUInt32(out var id) ? id : 0u).ToList();
                    ctx.Check(ids.All(id => id != 0), $"{scope}: pending holds item ids");
                    return !ids.Contains(LgMap);
                }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2));
                ctx.Check(ready, $"{scope}: ready within 30 s");

                ctx.Check(e.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array, $"{scope}: items");
                var item = items.EnumerateArray().FirstOrDefault(i => i.TryGetProperty("itemId", out var id) && id.TryGetUInt32(out var n) && n == LgMap);
                ctx.Check(item.ValueKind == JsonValueKind.Object, $"{scope}: the map is in items");
                LgString(ctx, item, "error", $"{scope} item");
                if (Str(item, "error").Length > 0)
                {
                    // Fails unless Universalis itself was down (the check throws).
                    var down = UniversalisOutage();
                    ctx.Check(down is not null, $"{scope}: {Str(item, "error")} (Universalis answered OK: an outage is the only excuse)");
                    ctx.Warn($"{scope}: {down}, price checks didn't run.");
                    continue;
                }
                if (item.TryGetProperty("fetchedUnixMs", out var f))
                    ctx.Check(f.TryGetInt64(out var ms) && ms > 0, $"{scope}: fetchedUnixMs is a positive integer");
                ctx.Check(item.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array, $"{scope}: levels");
                foreach (var l in levels.EnumerateArray())
                {
                    ctx.Equal(JsonValueKind.Object, l.ValueKind, $"{scope}: level entry");
                    LgString(ctx, l, "level", $"{scope} level");
                }
                var level = levels.EnumerateArray().FirstOrDefault(l => Str(l, "level").Equals(scope, StringComparison.OrdinalIgnoreCase));
                ctx.Check(level.ValueKind == JsonValueKind.Object, $"{scope}: a level named '{scope}'");
                LgString(ctx, level, "location", scope);
                var location = Str(level, "location");
                if (scope == "reachable")
                {
                    ctx.Check(location.Contains("Oceania"), $"reachable covers Materia: {location}");
                    ctx.Check(location.Contains(home.RegionName), $"reachable covers {home.RegionName}: {location}");
                }
                if (!level.TryGetProperty("nq", out var nq) || nq.ValueKind != JsonValueKind.Object
                    || !nq.TryGetProperty("minListing", out var min) || min.ValueKind != JsonValueKind.Object)
                {
                    ctx.Warn($"{scope}: no NQ listing at {location}.");
                    continue;
                }
                ctx.Check(min.TryGetProperty("price", out var price) && price.TryGetInt64(out var gil) && gil > 0, $"{scope}: nq.minListing.price is a positive int64");
                LgString(ctx, min, "world", $"{scope} minListing");
                LgString(ctx, min, "age", $"{scope} minListing");
                // The world scope leaves world off (it's the location); age is absent when Universalis gives none.
                var where = Str(min, "world") is { Length: > 0 } mw ? mw : location;
                var age = Str(min, "age") is { Length: > 0 } ma ? $", {ma}" : string.Empty;
                ctx.Note($"{scope} ({location}): {price.GetInt64():N0} gil on {where}{age}");
            }
        }, 150);

        yield return T(A, "GetCheapestPerWorld in LootGoblin's shape, home region and Oceania", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            var home = await Game(() => Worlds.HomeWorld()!);
            foreach (var region in new[] { home.RegionName, "Oceania" }.Distinct())
            {
                var regionId = RegionRules.IdOf(region);
                var body = JsonSerializer.Serialize(new { itemId = LgMap, region, perWorld = 3, refresh = true });
                JsonElement e = default;
                // LootGoblin's budget: the same request every second for up to 20 s.
                var ready = await ctx.WaitUntil(async () =>
                {
                    e = Json(await IpcGame("Emptor.GetCheapestPerWorld", body));
                    ctx.Equal(JsonValueKind.Object, e.ValueKind, $"{region}: root");
                    return Str(e, "state") != "pending";
                }, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1));
                ctx.Check(ready, $"{region}: ready within 20 s");
                if (Str(e, "state") == "rejected")
                {
                    var down = UniversalisOutage();
                    ctx.Check(down is not null, $"{region}: {Str(e, "message")} (Universalis answered OK: an outage is the only excuse)");
                    ctx.Warn($"{region}: {down}, listing checks didn't run.");
                    continue;
                }
                ctx.Equal("ready", Str(e, "state"), $"{region}: state");
                ctx.Equal(region, Str(e, "region"), $"{region}: region");
                ctx.Check(e.TryGetProperty("itemId", out var item) && item.TryGetUInt32(out var itemId) && itemId == LgMap, $"{region}: itemId");
                ctx.Check(e.TryGetProperty("fetchedUnixMs", out var f) && f.TryGetInt64(out var ms)
                    && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ms < 15 * 60_000, $"{region}: fetchedUnixMs is recent");
                ctx.Check(e.TryGetProperty("worlds", out var worlds) && worlds.ValueKind == JsonValueKind.Array, $"{region}: worlds");
                if (e.TryGetProperty("warnings", out var warnings))
                    ctx.Warn($"{region}: {warnings}");
                var count = 0;
                var cheapest = (World: string.Empty, Gil: long.MaxValue);
                foreach (var w in worlds.EnumerateArray())
                {
                    count++;
                    LgString(ctx, w, "world", $"{region} world");
                    var known = w.TryGetProperty("worldId", out var wid) && wid.TryGetUInt32(out var id) ? await Game(() => Worlds.ById(id)) : null;
                    ctx.Check(known is not null && known.RegionId == regionId && known.Name == Str(w, "world"), $"{region}: {Str(w, "world")} is a world of {region}");
                    ctx.Check(w.TryGetProperty("listings", out var ls) && ls.ValueKind == JsonValueKind.Array && ls.GetArrayLength() is >= 1 and <= 3,
                        $"{region}: {Str(w, "world")} has 1 to 3 listings");
                    long last = 0;
                    foreach (var l in ls.EnumerateArray())
                    {
                        var price = l.TryGetProperty("unitPrice", out var p) && p.TryGetInt64(out var pv) ? pv : 0;
                        var qty = l.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var qv) ? qv : 0;
                        var gil = l.TryGetProperty("gilWithTax", out var g) && g.TryGetInt64(out var gv) ? gv : 0;
                        ctx.Check(price > 0 && qty > 0, $"{region}: {Str(w, "world")}: price and quantity");
                        ctx.Check(price >= last, $"{region}: {Str(w, "world")}: cheapest first");
                        ctx.Check(gil >= price * qty && gil <= price * qty * 3 / 2, $"{region}: {Str(w, "world")}: gilWithTax {gil} for {price} x {qty}");
                        ctx.Check(l.TryGetProperty("hq", out var hq) && hq.ValueKind is JsonValueKind.True or JsonValueKind.False, $"{region}: hq is a boolean");
                        ctx.Check(l.TryGetProperty("lastReviewUnixMs", out var r) && r.TryGetInt64(out var rv) && rv > 1_000_000_000_000, $"{region}: lastReviewUnixMs");
                        last = price;
                        if (gil < cheapest.Gil)
                            cheapest = (Str(w, "world"), gil);
                    }
                }
                if (count == 0)
                    ctx.Warn($"{region}: no listings of the map on any world.");
                else
                    ctx.Note($"{region}: {count} world(s); cheapest {cheapest.Gil:N0} gil with tax on {cheapest.World}");
            }
        }, 60);
    }

    /// <summary>
    /// LootGoblin's order for a map already in the bags (it never sends one: it checks
    /// its bags first): stops as UniqueHeld before any listing, nothing bought.
    /// </summary>
    private static async Task LootGoblinHeldMap(TestContext ctx)
    {
        var maps = await Game(() => ItemResolver.UniqueMarketable()
            .Where(id => ItemResolver.GetName(id).StartsWith("Timeworn", StringComparison.Ordinal) && Inventory.Held(id) > 0).ToList());
        if (maps.Count == 0) ctx.Skip("You hold no timeworn map.");
        var e = await RunOrder(ctx, LgOrder(maps[0], 1), TimeSpan.FromMinutes(3));
        var item = e.GetProperty("items")[0];
        ctx.Equal("UniqueHeld", Str(item, "stoppedReason"), "stopped reason");
        ctx.Equal(0, item.GetProperty("purchasedQuantity").GetInt32(), "bought");
        ctx.Note($"{Str(item, "itemName")}: {Str(item, "stoppedReason")}");
    }

    // ---- in game: travel, no purchases ------------------------------------------------------

    /// <summary>An Emptor.SubmitOrder order, polled through Emptor.GetOrder.</summary>
    private static async Task<JsonElement> RunOrder(TestContext ctx, string json, TimeSpan timeout)
    {
        ctx.Detail($"SubmitOrder request: {json}");
        var before = await AllaganBefore(ctx, ReplyItems(Json(json)).Select(i => i.ItemId));
        var submit = Json(await IpcGame("Emptor.SubmitOrder", json));
        ctx.Check(Str(submit, "state") != "rejected", $"SubmitOrder state {Str(submit, "state")}: {Str(submit, "message")}");
        var reply = await AwaitOrder(ctx, Str(submit, "orderId"), timeout);
        ctx.Detail($"GetOrder reply: {reply.GetRawText()}");
        await AllaganAfter(ctx, before, ReplyItems(reply).GroupBy(i => i.ItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Bought)));
        return reply;
    }

    /// <summary>itemId and purchasedQuantity of each entry of a request's or reply's "items".</summary>
    private static List<(uint ItemId, int Bought)> ReplyItems(JsonElement e)
        => e.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray()
                .Where(i => i.TryGetProperty("itemId", out var id) && id.ValueKind == JsonValueKind.Number)
                .Select(i => (i.TryGetProperty("itemId", out var id) ? id.GetUInt32() : 0u,
                              i.TryGetProperty("purchasedQuantity", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : 0))
                .ToList()
            : new();

    private static string? allaganUnavailableRun;

    /// <summary>
    /// Allagan Tools' counts of these items before a buy, for <see cref="AllaganAfter"/>; null (noted once a run)
    /// when Allagan Tools isn't there.
    /// </summary>
    private static async Task<Dictionary<uint, uint>?> AllaganBefore(TestContext ctx, IEnumerable<uint> itemIds)
    {
        var ids = itemIds.Where(id => id != 0).Distinct().ToList();
        var counts = await Game(() => AllaganToolsCheck.Available() ? ids.Select(id => (id, n: AllaganToolsCheck.Count(id))).ToList() : null);
        if (counts is null || counts.Any(c => c.n is null))
        {
            if (SelfTestRunner.CurrentRunId != allaganUnavailableRun)
            {
                allaganUnavailableRun = SelfTestRunner.CurrentRunId;
                ctx.Note("Allagan Tools not available: independent purchase check skipped.");
            }
            return null;
        }
        return counts.ToDictionary(c => c.id, c => c.n!.Value);
    }

    /// <summary>
    /// Allagan Tools saw exactly what Emptor reported bought: its count rose by that much (it updates from inventory
    /// events, so give it up to 10 s), and not at all where Emptor bought nothing.
    /// </summary>
    private static async Task AllaganAfter(TestContext ctx, Dictionary<uint, uint>? before, Dictionary<uint, int> bought)
    {
        if (before is null)
            return;
        foreach (var (id, start) in before)
        {
            var n = bought.GetValueOrDefault(id);
            long seen = 0;
            async Task<bool> Matches()
            {
                seen = (long)(await Game(() => AllaganToolsCheck.Count(id)) ?? start) - start;
                return seen == n;
            }
            if (n > 0)
                await ctx.WaitUntil(Matches, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(500));
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ctx.Token);
                await Matches();
            }
            var name = await Game(() => ItemResolver.GetName(id));
            ctx.Check(seen == n, $"Allagan Tools saw {seen:+0;-0;+0} of {name} (Emptor reported {n})");
        }
    }

    /// <summary>A one-item Emptor.SubmitOrder order, polled through Emptor.GetOrder.</summary>
    private static Task<JsonElement> RunSubmit(TestContext ctx, uint itemId, int quantity, long maxUnitPrice, TimeSpan timeout,
        string? city = null, long budget = 0, bool skipTravel = false)
        => RunOrder(ctx, JsonSerializer.Serialize(new
        {
            totalGilBudget = budget,
            city,
            skipTravel,
            items = new[] { new { itemId, quantity, maxUnitPrice } },
        }), timeout);

    private static async Task<JsonElement> AwaitOrder(TestContext ctx, string id, TimeSpan timeout)
    {
        JsonElement e = default;
        var done = await ctx.WaitUntil(async () =>
        {
            e = Json(await IpcGame("Emptor.GetOrder", id));
            return Str(e, "state") is "completed" or "failed" or "cancelled" or "rejected";
        }, timeout, TimeSpan.FromSeconds(1));
        if (!done)
        {
            await Game(() => Plugin.Instance.Orders.Cancel(id));
            ctx.Check(false, "Order did not finish in time (cancelled it).");
        }
        return e;
    }

    private static IEnumerable<SelfTest> InGameTests()
    {
        const string A = "In game";

        yield return T(A, "Visit every market board", TestKind.MovesCharacter, BoardTour, 2400,
            "Teleports to each city's board on this world and reads listings at each one. Along the way: the unique-item "
            + "checks, (when buying is allowed) the one API buy, and in Gridania, Limsa Lominsa and Ul'dah a world hop's "
            + "walk and free aethernet to the world-change aetheryte (no hop). Ends with the trip back to where you started. "
            + "Its parts (one per city, and the board checks) can be ticked on their own.", parts: TourParts);

        yield return T(A, "Gateway walks here: each ends where Lifestream can take over", TestKind.Offline, GatewayWalksHere, 120,
            "In Gridania, Limsa Lominsa or Ul'dah, without moving: every aetheryte and shard of this zone is found as a loaded "
            + "object, no two as the same one, and the navigation plugin's path to where a world hop's gateway walk heads ends inside "
            + "Lifestream's range of the real shard (11 y flat and 3D), or within the walk's reach of the real aetheryte. "
            + "Run it once in each zone of the three cities.");

        yield return T(A, "Board checks without the tour", TestKind.Online, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (LongTests.RunsTourPart(SelfTestRunner.CurrentTests, TourChecksPart)) ctx.Skip("The market board tour runs these checks.");
            if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
            var skipTravel = await AtABoard(ctx);
            var world = await Game(() => Worlds.CurrentWorld()!.Name);
            var failures = new List<string>();
            foreach (var (name, run) in await BoardChecks(ctx, world, skipTravel))
            {
                try
                {
                    await run();
                    ctx.Note($"  {name}: ok");
                }
                catch (TestSkippedException ex) { ctx.Note($"  {name}: skipped ({ex.Message})"); }
                catch (TestFailedException ex) { failures.Add($"{name}: {ex.Message}"); }
            }
            ctx.Check(failures.Count == 0, $"board check problems: {TestContext.Names(failures, "; ")}");
        }, 900, "When the market board tour doesn't run (turned off in Long tests, or moves not allowed): the tour's unique-item "
                + "and LootGoblin checks, at the board in reach (or, with moves allowed, the one Emptor goes to).");

        yield return T(A, "Visit another world in this data centre and come back", TestKind.MovesCharacter, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
            if (!await Game(() => Lifestream.Available)) ctx.Skip("Lifestream is not loaded.");
            var (start, other) = await Game(() =>
            {
                var cur = Worlds.CurrentWorld()!;
                var o = Worlds.AllPublic().Where(w => w.DcName == cur.DcName && w.Id != cur.Id && w.IsPublic).OrderBy(w => w.Name).FirstOrDefault();
                return (cur, o);
            });
            if (other is null) ctx.Skip("No other world in this data centre.");
            var id = (await SampleIds(ctx))[0];

            var there = await RunOrder(ctx, JsonSerializer.Serialize(new { world = other!.Name, items = new[] { new { itemId = id, quantity = 0, maxUnitPrice = 1 } } }), TimeSpan.FromMinutes(8));
            ctx.Equal("completed", Str(there, "state"), $"going ({Str(there, "message")})");
            ctx.Equal(other.Id, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), $"now on {other.Name}");

            var back = await RunOrder(ctx, JsonSerializer.Serialize(new { world = start.Name, items = new[] { new { itemId = id, quantity = 0, maxUnitPrice = 1 } } }), TimeSpan.FromMinutes(8));
            ctx.Equal("completed", Str(back, "state"), $"returning ({Str(back, "message")})");
            ctx.Equal(start.Id, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), $"back on {start.Name}");
        }, 1080);
    }

    // ---- spending (small, capped) ------------------------------------------------------------

    /// <summary>
    /// Buying tests in a full run: the API buy (in the board tour, or standalone when the tour doesn't run), the
    /// can't-equip gear buy and, with moves and unless turned off in Long tests, the trip.
    /// </summary>
    public static int BuyingTestCount(bool moves, bool spend, ICollection<string>? off = null)
        => !spend ? 0 : 2 + (moves && off?.Contains(LongTests.Trip) != true ? 1 : 0);

    public static string SpendSummary(bool moves, bool spend, long cap, ICollection<string>? off = null)
    {
        var n = BuyingTestCount(moves, spend, off);
        return "This applies to each buying test on its own, not to the whole run. With your current options a full run has "
               + $"{n} buying test{(n == 1 ? string.Empty : "s")}, so it can spend up to {n * cap:N0} gil on items. "
               + "Teleport and travel fees are not included.";
    }

    private static IEnumerable<SelfTest> SpendingTests()
    {
        const string A = "Spends gil";

        yield return T(A, "Buy one item through the API here (capped)", TestKind.SpendsGil, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (LongTests.RunsTourPart(SelfTestRunner.CurrentTests, TourChecksPart)) ctx.Skip("The market board tour does this buy.");
            if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
            var skipTravel = await AtABoard(ctx);
            var world = await Game(() => Worlds.CurrentWorld()!.Name);
            var uniques = await Game(ItemResolver.UniqueMarketable);
            await BuyThroughApi(ctx, await Listings(ctx, uniques, world), skipTravel);
        }, 480);

        yield return T(A, "Buy gear your job can't wear (capped)", TestKind.SpendsGil, BuyCantEquipGear, 1080,
            "Buys one cheap piece of gear the current job can't wear, so the game asks \"You cannot currently equip this item\" "
            + "and Emptor must tick that dialog's checkbox. Picks from six cheap, often-sold pieces: gladiator/paladin swords and blacksmith tools; "
            + "with moves allowed it may buy on another world in the data centre and come back. If only gear your job can wear "
            + "is listed, it skips and names a job to switch to. Covered for free when the API buy already bought such gear.");

        yield return T(A, "Run a small two-item trip and return to the start", TestKind.SpendsGil, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (!Config.SelfTestAllowMoves) ctx.Skip("The trip changes worlds: allow tests that move your character.");
            if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
            var cap = Config.SelfTestSpendCap;
            var ids = await SampleIds(ctx);
            var startWorld = await Game(() => Worlds.CurrentWorld()!.Id);
            var req = new TripRequest
            {
                ClientRequestId = "selftest",
                Preset = TripPreset.Cheapest,
                MaxStops = 2,
                SubtractInventory = false,
                TotalGilBudget = cap,
                EndLocation = TripEndLocation.StartLocation,
            };

            // Item 1: a sample item sized to two stacks on one world, for the purchase loop.
            var regions = await Game(() => TripPlanningService.RegionsFor(req));
            // Only what the trip may plan on: it drops older listings and excluded worlds.
            var rules = await Game(() => TripPlanningService.OptionsFor(req));
            var listed = (await Listings(ctx, ids, regions)).Where(l => !l.Hq && !rules.ExcludedWorldIds.Contains(l.WorldId)
                && (rules.MaxListingAgeHours <= 0 || AgeHours(l) < rules.MaxListingAgeHours - 1)).ToList();
            static long Cost(MarketListing l) => l.UnitPrice * l.Quantity;
            var stacks = listed.GroupBy(l => (l.ItemId, l.WorldId))
                .Select(g => g.OrderBy(AgeBucket).ThenBy(Cost).Take(2).ToList())
                .Where(p => p.Count == 2 && p.Sum(Cost) * 1.1 <= cap)
                .OrderBy(p => p.Sum(Cost))
                .FirstOrDefault();
            if (stacks is null)
            {
                var one = listed.Where(l => Cost(l) * 1.1 <= cap).OrderBy(AgeBucket).ThenBy(Cost).FirstOrDefault();
                if (one is null) ctx.Skip($"No sample-item stack in {string.Join(", ", regions)} costs under {cap:N0} gil.");
                stacks = new List<MarketListing> { one! };
                ctx.Warn("No sample item has two stacks on one world within the limit: the multi-stack purchase loop isn't exercised this run.");
            }
            var item1 = stacks[0].ItemId;
            var qty1 = stacks.Sum(l => l.Quantity);
            var (name1, world1) = await Game(() => (ItemResolver.GetName(item1), Worlds.ById(stacks[0].WorldId)?.Name ?? $"world {stacks[0].WorldId}"));
            ctx.Note($"Item 1: {qty1}x {name1}, sized to {stacks.Count} stack(s) on {world1}: "
                     + string.Join(" + ", stacks.Select(l => $"{l.Quantity} @ {l.UnitPrice:N0}")) + ".");
            // Pinned: a cheaper single stack elsewhere would otherwise win (Malboro's 2 @ 10 against Brynhildr's 1 @ 10 + 1 @ 20).
            req.Items.Add(new TripRequestItem { ItemId = item1, Quantity = qty1, Quality = QualityFilter.NqOnly, Overshoot = OvershootPolicy.Skip, PinWorld = world1 });

            // Item 2: a unique item already held. It must cost nothing: planned 0, noted, bought 0.
            var unique = await Game(() => ItemResolver.UniqueMarketable().FirstOrDefault(id => Inventory.Held(id) > 0));
            if (unique != 0)
                req.Items.Add(new TripRequestItem { ItemId = unique, Quantity = 1 });

            var gilBefore = await Game(() => GameState.GetGil());
            var allagan = await AllaganBefore(ctx, req.Items.Select(i => i.ItemId));
            var trip = await Game(() => Plugin.Instance.Trips.Submit(req, null, fromUi: false));
            var done = await ctx.WaitUntil(() => Task.FromResult(trip.IsTerminal), TimeSpan.FromMinutes(18), TimeSpan.FromSeconds(1));
            if (!done)
            {
                await Game(() => Plugin.Instance.Trips.Cancel(trip.TripId));
                ctx.Check(false, "Trip did not finish in 18 minutes (cancelled it).");
            }
            if (trip.Plan is { } plan)
                ctx.Note($"Plan: {plan.Legs.Count} stop(s), about {plan.TotalGil:N0} gil: " + string.Join("; ", plan.Legs.Select(l =>
                    $"{l.World.Name}: " + string.Join(", ", l.Items.Select(i => $"{i.Quantity}x item {i.ItemId} in {i.Purchases.Count} stack(s)")))));
            foreach (var u in trip.Plan?.Unplannable ?? new())
                ctx.Note($"Not planned: {u.MissingQuantity}x {u.Name}: {u.Reason}");
            ctx.Note($"Trip result: {trip.State}, {trip.Message}");
            ctx.Spent(trip.TotalGilSpent);
            ctx.Equal(TripState.Completed, trip.State, $"trip state ({trip.Message})");
            ctx.Check(trip.TotalGilSpent <= cap, SpentText(trip.TotalGilSpent, cap));
            ctx.Equal(startWorld, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), "back on the start world");
            CheckGil(ctx, gilBefore, await Game(() => GameState.GetGil()), trip.TotalGilSpent, "the trip", travelFees: true);
            await AllaganAfter(ctx, allagan, trip.Items.Values.GroupBy(i => i.ItemId).ToDictionary(g => g.Key, g => g.Sum(i => i.Bought)));

            var planned = trip.Plan?.Legs.SelectMany(l => l.Items).Where(i => i.ItemId == item1).Sum(i => i.Purchases.Count) ?? 0;
            var made = trip.Legs.Where(l => l.Order is not null).SelectMany(l => l.Order!.Items).Where(r => r.ItemId == item1).Sum(r => r.Purchases.Count);
            ctx.Note($"Item 1: {made} purchase(s), {planned} planned, {stacks.Count} chosen.");
            if (stacks.Count == 2 && planned < 2)
                ctx.Warn($"Item 1 was planned in {planned} stack(s), not the 2 chosen on {world1}: the multi-stack loop isn't exercised this run.");
            // A refused prompt or an unclear result is Emptor's fault, never the market's: it fails.
            var broken = trip.Legs.Where(l => l.Order is not null).SelectMany(l => l.Order!.Items)
                .Where(r => r.StoppedReason is StopReason.PromptMismatch or StopReason.Indeterminate)
                .Select(r => $"{r.ItemName} ({r.StoppedReason})").ToList();
            ctx.Check(broken.Count == 0, $"purchases stopped on a refused prompt or an unclear result: {TestContext.Names(broken)}");
            if (made == 0)
            {
                var why = trip.Legs.Where(l => l.Order is not null).SelectMany(l => l.Order!.Items)
                    .Where(r => r.ItemId == item1).Select(r => r.StoppedReason.ToString()).Distinct();
                ctx.Warn($"The trip bought none of item 1 ({TestContext.Names(why)}): stale listings or everything over budget.");
            }
            else if (made == 1 && planned >= 2)
                ctx.Warn("Item 1 took 1 purchase where 2 were planned: the multi-stack purchase loop wasn't exercised.");

            if (unique == 0)
            {
                ctx.Note("No marketable unique item is held: the trip's unique check didn't run.");
                return;
            }
            var (uname, held) = await Game(() => (ItemResolver.GetName(unique), Inventory.Held(unique)));
            ctx.Equal(0, trip.Plan?.Legs.SelectMany(l => l.Items).Where(i => i.ItemId == unique).Sum(i => i.Quantity) ?? 0, $"{uname}: planned in any stop");
            var note = UniqueRules.Note(uname, 1, Math.Max(1, held));
            ctx.Check(note is not null && trip.Plan?.Warnings.Contains(note) == true, $"plan warnings carry \"{note}\"");
            ctx.Equal(0, trip.Items.Values.Where(i => i.ItemId == unique).Sum(i => i.Bought), $"{uname}: bought");
        }, 1140, alsoMoves: true);

        yield return T(A, "Congested world: skip it and buy elsewhere", TestKind.SpendsGil, async ctx =>
        {
            await RequireLoggedIn(ctx);
            if (!Config.SelfTestAllowMoves) ctx.Skip("The test changes worlds: allow tests that move your character.");
            if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
            var name = Config.SelfTestCongestedWorld;
            if (string.IsNullOrWhiteSpace(name))
                ctx.Skip("Type a world that is congested right now (greyed out in the World Visit list) in \"Congested world to test\".");
            var (target, startWorld, reach) = await Game(() =>
            {
                var w = Worlds.Resolve(name);
                return (w, Worlds.CurrentWorld()!.Id, w is not null && w.IsPublic && Worlds.IsReachable(w));
            });
            if (target is null) ctx.Skip($"\"{name}\" isn't a world.");
            if (!reach) ctx.Skip($"{target!.Name} isn't a public world your character can travel to.");
            if (target!.Id == startWorld) ctx.Skip($"You're on {target.Name}: stand on another world to test visiting it.");

            // One cheap sample unit: phase 1 never buys it when the world refuses; phase 2 buys it elsewhere.
            var cap = Config.SelfTestSpendCap;
            var ids = await SampleIds(ctx);
            var probe = new TripRequest { SubtractInventory = false };
            var regions = await Game(() => TripPlanningService.RegionsFor(probe));
            var pick = (await Listings(ctx, ids, regions)).Where(l => !l.Hq && l.UnitPrice * 1.1 <= cap)
                .OrderBy(AgeBucket).ThenBy(l => l.UnitPrice).FirstOrDefault();
            if (pick is null) ctx.Skip($"No sample item has a listing under {cap:N0} gil in {string.Join(", ", regions)}.");
            var item = pick!.ItemId;
            var itemName = await Game(() => ItemResolver.GetName(item));
            ctx.Note($"Item: 1x {itemName}, up to {cap:N0} gil.");

            // Phase 1: an order pinned to the congested world.
            await Game(() => WorldCongestion.Forget(target.Id));
            var asked = DateTime.UtcNow;
            var order = await Game(() => Plugin.Instance.Orders.Submit(new BuyRequest
            {
                ClientRequestId = "selftest-congestion",
                TotalGilBudget = cap,
                World = target.Name,
                CheapestBoard = true,
                Items = { new BuyRequestItem { ItemId = item, Quantity = 1, MaxUnitPrice = cap, Overshoot = OvershootPolicy.Skip } },
            }, fromUi: false));
            if (!await ctx.WaitUntil(() => Task.FromResult(order.IsTerminal), TimeSpan.FromMinutes(4), TimeSpan.FromMilliseconds(250)))
            {
                await Game(() => Plugin.Instance.Orders.Cancel(order.OrderId));
                ctx.Check(false, $"the order to {target.Name} didn't finish in 4 minutes (cancelled it)");
                return;
            }
            var ended = DateTime.UtcNow;
            ctx.Note($"Order to {target.Name}: {order.State}, {order.Shown}");
            ctx.Spent(order.TotalGilSpent);
            var refused = await Game(() => WorldCongestion.LastSeenUtc) > asked;
            if (!refused)
            {
                ctx.Warn($"{target.Name} wasn't congested: the game never refused the visit, so the refusal and fallback checks didn't run.");
                ctx.Check(order.TotalGilSpent <= cap, SpentText(order.TotalGilSpent, cap));
                var home = await Game(() => Worlds.ById(startWorld)!.Name);
                if (await Game(() => Worlds.CurrentWorld()?.Id ?? 0) != startWorld && await Game(() => Lifestream.ChangeWorld(home)))
                    await ctx.WaitUntil(() => Game(() => Worlds.CurrentWorld()?.Id == startWorld && !GameState.IsBetweenAreas && !Lifestream.IsBusy()),
                        TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1));
                ctx.Equal(startWorld, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), "back on the start world");
                return;
            }
            else
            {
                ctx.Equal(OrderState.Failed, order.State, "the order to the congested world fails");
                var expect = MarketBuyRunner.CongestedText(target.Name, recent: false);
                ctx.Check(order.Shown.Contains(expect, StringComparison.Ordinal) || order.Message.Contains(expect, StringComparison.Ordinal),
                    $"the order says \"{expect}\" (it says \"{order.Shown}\")");
                ctx.Equal(startWorld, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), "still on the start world");
                var clear = await ctx.WaitUntil(() => Game(() => !Lifestream.IsBusy()
                        && !GameState.IsAddonReady("WorldTravelSelect") && !GameState.IsAddonReady("SelectYesno")
                        && !GameState.IsAddonReady("SelectOk") && GameState.GetTeleportBlock() is null),
                    TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
                var state = await Game(() => $"Lifestream busy={Lifestream.IsBusy()}, World Visit open={GameState.IsAddonReady("WorldTravelSelect")}, "
                                              + $"Yes/No open={GameState.IsAddonReady("SelectYesno")}, block={GameState.GetTeleportBlock() ?? "none"}");
                ctx.Check(clear, $"within 3 s of the refusal: Lifestream stopped, World Visit window and dialogs closed, free to teleport ({state})");
                ctx.Note($"Cleared {(DateTime.UtcNow - ended).TotalSeconds:0.0} s after the order ended ({state}).");
                ctx.Check(await Game(() => WorldCongestion.IsAvoided(target.Id, DateTime.UtcNow)), $"{target.Name} is skipped for the next hour");
                ctx.Check(await Game(() => TripPlanningService.OptionsFor(new TripRequest()).ExcludedWorldIds.Contains(target.Id)),
                    $"trip plans leave {target.Name} out");
            }

            // Phase 2: the same unit as a trip; the planner must not send it to the skipped world.
            var req = new TripRequest
            {
                ClientRequestId = "selftest-congestion",
                Preset = TripPreset.Cheapest,
                MaxStops = 1,
                SubtractInventory = false,
                TotalGilBudget = cap,
                EndLocation = TripEndLocation.StartLocation,
                Items = { new TripRequestItem { ItemId = item, Quantity = 1, MaxUnitPrice = cap, Quality = QualityFilter.NqOnly, Overshoot = OvershootPolicy.Skip } },
            };
            var gilBefore = await Game(() => GameState.GetGil());
            var trip = await Game(() => Plugin.Instance.Trips.Submit(req, null, fromUi: false));
            if (!await ctx.WaitUntil(() => Task.FromResult(trip.IsTerminal), TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(1)))
            {
                await Game(() => Plugin.Instance.Trips.Cancel(trip.TripId));
                ctx.Check(false, "the fallback trip didn't finish in 12 minutes (cancelled it)");
            }
            var stops = trip.Plan?.Legs.Select(l => l.World.Name).ToList() ?? new List<string>();
            ctx.Note($"Fallback trip: {trip.State}, {trip.Message}; stops: {TestContext.Names(stops)}.");
            ctx.Spent(trip.TotalGilSpent);
            ctx.Check(trip.Plan?.Legs.All(l => l.World.Id != target.Id) ?? true, $"the fallback trip doesn't plan {target.Name}");
            ctx.Equal(TripState.Completed, trip.State, $"fallback trip state ({trip.Message})");
            var bought = trip.Items.Values.Sum(i => i.Bought);
            if (bought == 0)
                ctx.Warn($"The fallback trip bought nothing ({trip.Message}): no listing within {cap:N0} gil was left.");
            ctx.Check(order.TotalGilSpent + trip.TotalGilSpent <= cap, SpentText(order.TotalGilSpent + trip.TotalGilSpent, cap));
            ctx.Equal(startWorld, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), "back on the start world");
            CheckGil(ctx, gilBefore, await Game(() => GameState.GetGil()), trip.TotalGilSpent, "the fallback trip", travelFees: true);
        }, 1080, "Runs only when ticked in Choose tests. Sends a one-item order to the world in \"Congested world to test\" (one "
                  + "turning visitors away right now): the game's refusal must stop Lifestream, close the World Visit window, fail the "
                  + "order as congested and skip the world for an hour. Then a one-item trip buys the item elsewhere and returns.",
            alsoMoves: true);
    }

    // ---- board tour and the buys it runs ---------------------------------------------------

    /// <summary>Territory each city's board stands in (the Ishgard board is in the Pillars).</summary>
    private static readonly Dictionary<string, uint> BoardTerritory = new()
    {
        ["uldah"] = 131, ["limsa"] = 129, ["gridania"] = 133, ["ishgard"] = 419,
        ["kugane"] = 628, ["crystarium"] = 819, ["sharlayan"] = 962, ["tuliyollal"] = 1185,
    };

    /// <summary>
    /// The board checks the tour runs between cities: a held unique item (refused), a listed one (single
    /// units only) and LootGoblin's order for a held map. The standalone test runs them when the tour doesn't.
    /// </summary>
    private static async Task<List<(string Name, Func<Task> Run)>> BoardChecks(TestContext ctx, string world, bool skipTravel)
    {
        // Unique items: one held (for the skip check) and one listed here (for the listing read).
        var uniques = await Game(ItemResolver.UniqueMarketable);
        var heldUnique = await Game(() => uniques.FirstOrDefault(id => Inventory.Held(id) > 0));
        var listedUnique = (await Listings(ctx, uniques, world)).Select(l => l.ItemId).FirstOrDefault();
        return new List<(string, Func<Task>)>
        {
            ("unique item already held", async () =>
            {
                if (heldUnique == 0) ctx.Skip("You hold no marketable unique item.");
                var e = await RunSubmit(ctx, heldUnique, 1, 1, TimeSpan.FromMinutes(3), skipTravel: skipTravel);
                var item = e.GetProperty("items")[0];
                ctx.Equal("UniqueHeld", Str(item, "stoppedReason"), $"{Str(item, "itemName")}: stopped reason");
                ctx.Equal(0, item.GetProperty("purchasedQuantity").GetInt32(), "bought");
            }),
            ("unique item listings", async () =>
            {
                if (listedUnique == 0) ctx.Skip($"No marketable unique item is listed on {world}.");
                var e = await RunSubmit(ctx, listedUnique, 0, 1_000_000, TimeSpan.FromMinutes(3), skipTravel: skipTravel);
                var item = e.GetProperty("items")[0];
                var ls = item.TryGetProperty("availableListings", out var a) ? a.EnumerateArray().ToList() : new List<JsonElement>();
                ctx.Check(ls.All(l => l.GetProperty("quantity").GetInt32() == 1), $"{Str(item, "itemName")}: every listing of a unique item is a single unit");
                ctx.Note($"{Str(item, "itemName")}: {ls.Count} single-unit listings.");
            }),
            ("LootGoblin order for a map already held", () => LootGoblinHeldMap(ctx)),
        };
    }

    /// <summary>
    /// Where a standalone board test runs: at the board in reach, or (moves allowed) wherever Emptor walks
    /// or travels to. Skips when neither. Returns skipTravel for the orders.
    /// </summary>
    private static async Task<bool> AtABoard(TestContext ctx)
    {
        var near = await Game(() => MarketBoardLocator.FindNearest(MarketBoardLocator.InteractDistance + 1.5f) is not null);
        if (!near && !Config.SelfTestAllowMoves)
            ctx.Skip("Stand next to a market board, or allow tests that move your character.");
        return near;
    }

    private static async Task GatewayWalksHere(TestContext ctx)
    {
        await RequireLoggedIn(ctx);
        if (await GatewayWalkChecks(ctx.Check, ctx.Note) is { } skip)
            ctx.Skip(skip);
    }

    /// <summary>
    /// Every aetheryte and shard of the zone a world hop's gateway walk can head for, without moving: found as its
    /// own loaded object, and the walker's route there accepted and ending where Lifestream takes over. The skip
    /// reason when nothing here can be checked.
    /// </summary>
    private static async Task<string?> GatewayWalkChecks(Action<bool, string> check, Action<string> note)
    {
        if (!Config.UseNavigation)
            return "Walking is turned off in the settings.";
        if (!await Game(() => Navigation.Available && Navigation.IsReady()))
            return $"{Navigation.Name} isn't loaded or its map of this zone isn't ready.";
        var (me, spots) = await Game(() => (GameState.PlayerPosition(),
            Aetherytes.InTerritory(GameState.TerritoryId).Where(s => BoardChooser.Gateways.Contains(s.MasterId)).ToList()));
        if (spots.Count == 0)
            return "Not in Gridania, Limsa Lominsa or Ul'dah: no gateway walk starts here.";

        // The object as the game has it, independent of the walk target the runner picks.
        var real = await Game(() => spots.Select(s => Aetherytes.LiveNear(s.Position, BoardChooser.LiveShardMatchFlat) is { } o
            ? (Id: (ulong?)o.GameObjectId, Pos: o.Position) : (null, default)).ToList());
        var loaded = Enumerable.Range(0, spots.Count).Where(i => real[i].Id is not null).ToList();
        foreach (var i in Enumerable.Range(0, spots.Count).Except(loaded))
            note($"{spots[i].Name}: not loaded from here");
        if (loaded.Count == 0)
            return "No aetheryte or shard of this zone is loaded from here.";
        foreach (var g in loaded.GroupBy(i => real[i].Id).Where(g => g.Count() > 1))
            check(false, $"{string.Join(" and ", g.Select(i => spots[i].Name))} resolve to the same object");

        foreach (var i in loaded)
        {
            var spot = spots[i];
            var real3 = real[i].Pos;
            var step = new GatewayStep(spot, spot.IsShard ? spot.MasterId : 0);
            var target = await Game(() => Aetherytes.GatewayWalkTarget(spot, out _));
            var (end, problem) = await WalkEnd(me, step with { WalkTo = spot with { Position = target } });
            if (end is not { } e)
            {
                check(false, $"{spot.Name}: {problem}");
                continue;
            }
            var reach = BoardChooser.GatewayReach(step);
            if (spot.IsShard)
                check(BoardChooser.InShardRange(e, real3),
                    $"{spot.Name}: the walk ends {ShardGap(e, real3)}, outside Lifestream's {BoardChooser.LifestreamShardRange:0} y");
            else
                check(ReturnPlanner.Flat(e, real3) <= reach, $"{spot.Name}: the walk ends {ShardGap(e, real3)}, past its {reach:0} y reach");
            var old = spot.Position == target ? end : (await WalkEnd(me, step)).End;
            note($"{spot.Name}: walk ends {ShardGap(e, real3)}; to the map position it would end "
                 + (old is { } o ? ShardGap(o, real3) : "nowhere (no spot or accepted route)"));
        }
        return null;
    }

    /// <summary>
    /// A world hop's gateway detour from the board, as the runner does it: walk to the shard, take the free aethernet
    /// to the world-change aetheryte. No world hop.
    /// </summary>
    private static async Task GatewayRide(TestContext ctx, string city, List<string> failures)
    {
        var step = await Game(() => BoardChooser.GatewayDetour(GameState.PlayerPosition(), Aetherytes.InTerritory(GameState.TerritoryId)));
        if (step is null)
        {
            ctx.Note("  gateway: already within Lifestream's reach");
            return;
        }
        if (!Config.UseNavigation || !await Game(() => Navigation.Available && Navigation.IsReady()))
        {
            ctx.Note("  gateway: skipped, walking is off or its map isn't ready");
            return;
        }
        var sw = Stopwatch.StartNew();
        // Right after an order the board window is still closing.
        await ctx.WaitUntil(() => Game(() => !Lifestream.IsBusy() && !GameState.IsBetweenAreas && !MarketBoardUi.IsBoardOpen() && !MarketBoardUi.IsResultOpen()),
            TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250));
        var (target, shard) = await Game(() => (Aetherytes.GatewayWalkTarget(step.WalkTo, out var live), live?.Position));
        var walker = new BoardWalker { Diag = m => Emptor.Logging.EmptorLog.Diag(m) };
        await Game(() => walker.StartGateway(step with { WalkTo = step.WalkTo with { Position = target } }));
        var status = BoardWalker.Status.Working;
        await ctx.WaitUntil(async () => (status = await Game(() => walker.Update(System.Numerics.Vector3.Distance(GameState.PlayerPosition(), target)))) != BoardWalker.Status.Working,
            TimeSpan.FromMinutes(2), TimeSpan.FromMilliseconds(50));
        if (status != BoardWalker.Status.Arrived)
        {
            await Game(walker.Stop);
            failures.Add($"{city} gateway: the walk to {step.WalkTo.Name} " + (status == BoardWalker.Status.Failed ? $"failed ({walker.FailReason})" : "didn't end in 2 minutes"));
            return;
        }
        if (step.AethernetTo == 0)
        {
            ctx.Note($"  gateway: walked to {step.WalkTo.Name} in {sw.Elapsed.TotalSeconds:0} s");
            return;
        }

        var me = await Game(GameState.PlayerPosition);
        if (shard is not { } s)
        {
            failures.Add($"{city} gateway: {step.WalkTo.Name} isn't loaded, so its real position is unknown");
            return;
        }
        if (!BoardChooser.InShardRange(me, s))
        {
            failures.Add($"{city} gateway: the walk ended {ShardGap(me, s)}, outside Lifestream's {BoardChooser.LifestreamShardRange:0} y");
            return;
        }
        var (gate, from) = await Game(() => (Aetherytes.Spot(step.AethernetTo), GameState.TerritoryId));
        if (gate is null || !await Game(() => Lifestream.AethernetTo(step.AethernetTo)))
        {
            failures.Add($"{city} gateway: Lifestream refused the aethernet to {Aetherytes.NameOf(step.AethernetTo)}");
            return;
        }
        // The runner's own arrival and "not taken" rules, watched for the whole ride.
        var lastSignal = DateTime.UtcNow;
        var notTaken = false;
        var arrived = await ctx.WaitUntil(() => Game(() =>
        {
            var busy = Lifestream.IsBusy();
            if (busy || GameState.IsBetweenAreas)
                lastSignal = DateTime.UtcNow;
            notTaken |= BoardChooser.AethernetNotTaken(GameState.TerritoryId != from, ReturnPlanner.Flat(GameState.PlayerPosition(), me), DateTime.UtcNow - lastSignal);
            return GameState.TerritoryId == gate.TerritoryId && !GameState.IsBetweenAreas && !busy
                   && System.Numerics.Vector3.Distance(GameState.PlayerPosition(), gate.Position) <= BoardChooser.GatewayWalkRange;
        }), MarketBuyRunner.GatewayTimeout, TimeSpan.FromMilliseconds(100));
        if (!arrived)
            failures.Add($"{city} gateway: no arrival at {gate.Name} within {MarketBuyRunner.GatewayTimeout.TotalSeconds:0} s of asking for the aethernet");
        if (notTaken)
            failures.Add($"{city} gateway: the 'not taken' rule fired during the aethernet ride");
        ctx.Note($"  gateway test ride, no hop follows: {step.WalkTo.Name} -> {gate.Name} in {sw.Elapsed.TotalSeconds:0} s, the walk ended {ShardGap(me, s)}");
    }

    /// <summary>
    /// Where a gateway walk's route ends, without moving, judged as the walker judges it (its spot search, path query
    /// and route check); null and why when the walker would refuse it.
    /// </summary>
    private static async Task<(System.Numerics.Vector3? End, string Problem)> WalkEnd(System.Numerics.Vector3 from, GatewayStep step)
    {
        var spot = await Game(() => BoardWalker.GatewaySpot(step));
        if (spot is not { } s)
            return (null, $"{Navigation.Name} has no standing spot within the walk's reach");
        var (found, slow) = await Route(s);
        if (found is null && !slow && Navigation.UsesMappingTheRealm)
            foreach (var other in await Game(() => BoardWalker.OtherSpots(from, step.WalkTo.Position, BoardChooser.GatewayReach(step), s)))
            {
                (found, slow) = await Route(s = other);
                if (found is not null || slow)
                    break;
            }
        if (found is not { } p)
            return (null, slow ? $"{Navigation.Name} didn't find a path within {BoardWalker.PathfindTimeout.TotalSeconds:0} s" : $"{Navigation.Name} found no path");
        var problem = await Game(() => BoardWalker.RouteProblem(p, from, s, step.WalkTo.Position, BoardChooser.GatewayReach(step), step.WalkTo.Name));
        return problem is null ? (p[^1], "") : (null, problem);

        async Task<(List<System.Numerics.Vector3>? Path, bool Slow)> Route(System.Numerics.Vector3 to)
        {
            var path = await Game(() => Navigation.Pathfind(from, to));
            if (path is null)
                return (null, false);
            if (await Task.WhenAny(path, Task.Delay(BoardWalker.PathfindTimeout)) != path)
                return (null, true);
            return (path.IsCompletedSuccessfully && path.Result.Count > 0 ? path.Result : null, path.IsCanceled);
        }
    }

    private static string ShardGap(System.Numerics.Vector3 at, System.Numerics.Vector3 shard)
        => string.Create(CultureInfo.InvariantCulture,
            $"{ReturnPlanner.Flat(at, shard):0.0} y flat, {System.Numerics.Vector3.Distance(at, shard):0.0} y 3D from it");

    private static async Task BoardTour(TestContext ctx)
    {
        await RequireLoggedIn(ctx);
        if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
        if (!await Game(() => Lifestream.Available)) ctx.Skip("Lifestream is not loaded.");
        var ids = await SampleIds(ctx);
        var (anchor, startWorld, world) = await Game(() => (StartAnchors.Capture(), Worlds.CurrentWorld()!.Id, Worlds.CurrentWorld()!.Name));
        if (anchor.Kind == StartKind.NoTeleport) ctx.Skip($"You can't teleport out of {anchor.ZoneName}.");
        ctx.Note($"Start: {anchor.Describe()} ({anchor.Kind}).");

        var failures = new List<string>();
        var extraFailures = 0;
        var withChecks = ctx.RunsPart(TourChecksPart);
        var extras = new Queue<(string Name, Func<Task> Run)>(withChecks ? await BoardChecks(ctx, world, skipTravel: false) : Array.Empty<(string, Func<Task>)>());
        if (withChecks && Config.SelfTestAllowSpend)
        {
            var uniqueListings = await Listings(ctx, await Game(ItemResolver.UniqueMarketable), world);
            extras.Enqueue(("API buy", () => BuyThroughApi(ctx, uniqueListings, skipTravel: false)));
        }

        async Task RunExtra()
        {
            if (extras.Count == 0)
                return;
            var (name, run) = extras.Dequeue();
            try
            {
                await run();
                ctx.Note($"  {name}: ok");
            }
            catch (TestSkippedException ex) { ctx.Note($"  {name}: skipped ({ex.Message})"); }
            catch (TestFailedException ex)
            {
                failures.Add($"{name}: {ex.Message}");
                extraFailures++;
                ctx.PartFailed(TourChecksPart);
            }
        }

        // The city we're in first: no teleport for it.
        var here = await Game(() => GameState.TerritoryId);
        var cities = MarketCities.All
            .OrderBy(c => BoardTerritory.GetValueOrDefault(c.Key) == here ? 0 : 1)
            .ToList();
        var visited = 0;
        var picked = cities.Count(c => ctx.RunsPart(c.Display));
        for (var i = 0; i < cities.Count; i++)
        {
            var c = cities[i];
            if (!ctx.RunsPart(c.Display))
                continue;
            var (failedBefore, extraBefore) = (failures.Count, extraFailures);
            try
            {
                await TourCity(c, i);
            }
            finally
            {
                if (failures.Count - failedBefore > extraFailures - extraBefore)
                    ctx.PartFailed(c.Display);
            }
        }

        async Task TourCity(MarketCity c, int i)
        {
            var aetheryte = ReturnPlanner.CityAetheryte[c.Key];
            var board = BoardTerritory[c.Key];
            if (!await Game(() => Aetherytes.IsUnlocked(aetheryte)))
            {
                ctx.Note($"{c.Display}: skipped, its aetheryte isn't attuned.");
                return;
            }
            var sw = Stopwatch.StartNew();
            var city = await Game(() => Aetherytes.Spot(aetheryte)?.TerritoryId ?? 0);
            var now = await Game(() => GameState.TerritoryId);
            if (now != board && now != city && !await TeleportTo(ctx, aetheryte, city))
            {
                failures.Add($"{c.Display}: the teleport to {await Game(() => Aetherytes.NameOf(aetheryte))} didn't arrive.");
                return;
            }

            // From the aetheryte the order finds the board itself: a walk, or the city's own route.
            var itemId = ids[i % ids.Count];
            JsonElement e;
            try
            {
                e = await RunSubmit(ctx, itemId, 0, 1_000_000, TimeSpan.FromMinutes(6), city: c.Key);
            }
            catch (TestFailedException ex)
            {
                failures.Add($"{c.Display}: {ex.Message}");
                return;
            }
            var item = e.GetProperty("items")[0];
            var reason = Str(item, "stoppedReason");
            var (at, dist) = await Game(() => (GameState.TerritoryId,
                MarketBoardLocator.FindNearest(30) is { } b ? System.Numerics.Vector3.Distance(b.Position, GameState.PlayerPosition()) : -1f));
            var read = item.TryGetProperty("availableListings", out var ls) ? ls.GetArrayLength() : 0;
            ctx.Note($"{c.Display} ({c.RouteKind}): board reached in {sw.Elapsed.TotalSeconds:0} s, {(dist < 0 ? "no board within 30 y" : $"{dist:0.0} y from it")}, "
                     + $"{read} listing(s) of {Str(item, "itemName")}, ended in zone {at}.");
            if (Str(e, "state") != "completed" || reason is not ("QuantityMet" or "NoListings"))
            {
                failures.Add($"{c.Display}: {Str(e, "state")} / {reason} ({Str(e, "message")})");
                return;
            }
            if (at != board)
                failures.Add($"{c.Display}: read listings in zone {at}, not at the {c.Display} board (zone {board}).");
            visited++;
            await RunExtra();
            if (BoardChooser.Gateways.Contains(aetheryte))
            {
                // The standalone check only sees the zone the run starts in; here it sees each world-change city's board zone.
                var skip = await GatewayWalkChecks((ok, m) => { if (!ok) failures.Add($"{c.Display} gateway walks: {m}"); }, m => ctx.Note($"  gateway walks: {m}"));
                if (skip is not null)
                    ctx.Note($"  gateway walks: skipped ({skip})");
                await GatewayRide(ctx, c.Display, failures);
            }
        }

        // Checks left over (cities skipped): run them at the last board.
        if (visited > 0)
            while (extras.Count > 0)
                await RunExtra();
        ctx.Note($"Visited {visited} of {picked} board(s) picked ({cities.Count} in all).");
        if (picked == 0)
            ctx.Skip(withChecks ? "No city board is ticked: the board checks need one to stand at." : "No part of the tour is ticked.");

        // Back to where the tour started.
        var settings = await Game(() => StartAnchors.SettingsFor(null));
        var back = new ReturnRunner
        {
            Log = m => Emptor.Logging.EmptorLog.Info("Tour way back: " + m),
            Diag = m => Emptor.Logging.EmptorLog.Diag(m),
        };
        await Game(() => back.Start(anchor, StartAnchors.Options(anchor, settings), settings));
        var done = await ctx.WaitUntil(async () => await Game(back.Update) == ReturnRunner.Status.Done, TimeSpan.FromMinutes(8), TimeSpan.FromMilliseconds(50));
        if (!done)
        {
            await Game(back.Cancel);
            failures.Add("The trip back didn't finish in 8 minutes.");
        }
        ctx.Note($"Way back: {back.Outcome}");
        ctx.Equal(startWorld, await Game(() => Worlds.CurrentWorld()?.Id ?? 0), "back on the start world");
        if (done && !back.BackAtStart)
            ctx.Warn($"Not back at the exact start: {back.Outcome}");

        ctx.Check(visited > 0, $"{visited} of {picked} picked board(s) visited");
        ctx.Check(failures.Count == 0, $"board problems: {TestContext.Names(failures, " | ")}");
    }

    /// <summary>Teleport with Lifestream and wait until the zone has loaded.</summary>
    /// <summary>
    /// Teleport once the character is free. Right after an order the board window is still closing
    /// (OccupiedInEvent) and Lifestream refuses: wait for that, then try up to 3 times.
    /// </summary>
    private static async Task<bool> TeleportTo(TestContext ctx, uint aetheryte, uint territory)
    {
        var name = await Game(() => Aetherytes.NameOf(aetheryte));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var free = await ctx.WaitUntil(
                () => Game(() => GameState.GetTeleportBlock() is null && !Lifestream.IsBusy() && !GameState.IsBetweenAreas
                                 && !MarketBoardUi.IsBoardOpen() && !MarketBoardUi.IsResultOpen()),
                TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250));
            if (!free)
                ctx.Detail($"teleport to {name}, try {attempt}: still busy after 20 s ({await Game(() => GameState.GetTeleportBlock() ?? (Lifestream.IsBusy() ? "Lifestream busy" : "board window open"))})");
            if (await Game(() => Lifestream.Teleport(aetheryte)))
            {
                ctx.Detail($"teleport to {name}, try {attempt}: accepted");
                return await ctx.WaitUntil(
                    () => Game(() => GameState.TerritoryId == territory && !GameState.IsBetweenAreas && !Lifestream.IsBusy()),
                    TimeSpan.FromSeconds(90), TimeSpan.FromMilliseconds(500));
            }
            ctx.Detail($"teleport to {name}, try {attempt}: Lifestream refused");
            await Task.Delay(TimeSpan.FromSeconds(2), ctx.Token);
        }
        return false;
    }

    /// <summary>Universalis listings for these items on one world.</summary>
    private static Task<List<MarketListing>> Listings(TestContext ctx, IReadOnlyCollection<uint> ids, string world)
        => Listings(ctx, ids, new[] { world });

    /// <summary>Universalis listings for these items in worlds, data centres or regions.</summary>
    private static async Task<List<MarketListing>> Listings(TestContext ctx, IReadOnlyCollection<uint> ids, IReadOnlyCollection<string> where)
    {
        ListingLookup? r = null;
        var ok = await ctx.WaitUntil(() =>
        {
            r = Plugin.Instance.Listings.Get(ids, where, refresh: false);
            return Task.FromResult(r.Pending.Count == 0);
        }, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
        if ((!ok || r!.Failed.Count > 0) && UniversalisOutage() is { } down)
            ctx.Skip($"{down}: no listings for {string.Join(", ", where)}.");
        ctx.Check(ok, $"listing data arrived for {string.Join(", ", where)}");
        return r!.Ready.Values.SelectMany(m => m.Listings).ToList();
    }

    /// <summary>
    /// The one purchase through Emptor.SubmitOrder: a unique item not held (ask 2, get 1, then a
    /// second order is refused), or, when none is listed within the limit, one small sample-item stack.
    /// </summary>
    private static async Task BuyThroughApi(TestContext ctx, List<MarketListing> uniqueListings, bool skipTravel)
    {
        var cap = Config.SelfTestSpendCap;
        var notHeld = await Game(() => uniqueListings.Select(l => l.ItemId).Distinct().Where(id => Inventory.Held(id) == 0).ToHashSet());
        // Gear this job can't wear first: one purchase then covers the "can't equip" test too. Stale listings last.
        var cantWear = await Game(() => EquipRules.CurrentJob() is { } j
            ? notHeld.Where(id => EquipRules.CantWear(j.JobId, j.Level, id)).ToHashSet() : new HashSet<uint>());
        var pick = uniqueListings
            .Where(l => notHeld.Contains(l.ItemId) && l.UnitPrice * 1.05 <= cap)
            .OrderBy(l => AgeBucket(l) == 2 ? 1 : 0).ThenBy(l => cantWear.Contains(l.ItemId) ? 0 : 1)
            .ThenBy(AgeBucket).ThenBy(l => l.UnitPrice).ThenByDescending(l => l.LastReviewUnixMs)
            .FirstOrDefault();
        if (pick is not null && cantWear.Contains(pick.ItemId))
            ctx.Note("The pick is gear your job can't wear: this buy also covers the \"can't equip\" test.");
        if (pick is not null)
        {
            await BuyUnique(ctx, pick, cap, skipTravel);
            return;
        }
        ctx.Warn($"No unique item you don't hold is listed under {cap:N0} gil: the unique purchase checks didn't run this time.");
        await BuySmallStack(ctx, cap, skipTravel);
    }

    /// <summary>Ask for 2 of a unique item: expect 1 bought, then a second order refused as already held.</summary>
    private static async Task BuyUnique(TestContext ctx, MarketListing pick, long cap, bool skipTravel)
    {
        var name = await Game(() => ItemResolver.GetName(pick.ItemId));
        var ceiling = (long)Math.Ceiling(pick.UnitPrice * 1.15);
        LogPick(ctx, "unique", name, pick);
        if (await Game(() => Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(pick.ItemId)?.EquipSlotCategory.RowId > 0))
            ctx.Note($"{name} is gear: the game may ask \"You cannot currently equip this item\" first, and Emptor ticks that dialog's checkbox.");
        var gilBefore = await Game(() => GameState.GetGil());
        var tickedBefore = MarketBuyRunner.EquipConfirms;
        var e = await RunSubmit(ctx, pick.ItemId, 2, ceiling, TimeSpan.FromMinutes(4), budget: cap, skipTravel: skipTravel);
        ctx.Equal("completed", Str(e, "state"), $"state ({Str(e, "message")})");
        if (BoardRetry(e.GetProperty("items")[0], cap, nqOnly: false) is { } retry)
        {
            // Universalis was stale; the board showed the real price. One retry, still at most one bought.
            ctx.Note($"{name}: not at {ceiling:N0} gil any more; retrying once at the board's cheapest, {retry.Price:N0} gil.");
            ceiling = retry.Price;
            e = await RunSubmit(ctx, pick.ItemId, 2, ceiling, TimeSpan.FromMinutes(4), budget: cap, skipTravel: skipTravel);
            ctx.Equal("completed", Str(e, "state"), $"retry state ({Str(e, "message")})");
        }
        var item = e.GetProperty("items")[0];
        var bought = item.GetProperty("purchasedQuantity").GetInt32();
        var reason = Str(item, "stoppedReason");
        var spent = e.GetProperty("totalGilSpent").GetInt64();
        ctx.Spent(spent);
        ctx.Check(spent <= cap, SpentText(spent, cap));
        ctx.Check(bought <= 1, $"{name}: bought {bought} of a unique item (at most 1)");
        if (bought == 0)
        {
            if (reason is "PriceExceeded" or "NoListings")
                ctx.Warn($"{name}: nothing bought ({reason}): the listing was gone and the board had none within the limit.");
            else
                ctx.Check(false, $"{name}: nothing bought: {reason}");
            return;
        }
        ctx.Equal("QuantityMet", reason, $"{name}: stopped reason after one");
        ctx.Equal(1, await Game(() => Inventory.Held(pick.ItemId)), $"{name}: held after the buy");
        CheckGil(ctx, gilBefore, await Game(() => GameState.GetGil()), spent, "the order");

        var again = await RunSubmit(ctx, pick.ItemId, 1, ceiling, TimeSpan.FromMinutes(3), budget: cap, skipTravel: skipTravel);
        var second = again.GetProperty("items")[0];
        ctx.Equal("UniqueHeld", Str(second, "stoppedReason"), $"{name}: a second one");
        ctx.Equal(0, second.GetProperty("purchasedQuantity").GetInt32(), $"{name}: bought a second one");
        ctx.Note($"Bought 1 {name} for {spent:N0} gil (asked for 2); a second order was refused.");
        var ticked = MarketBuyRunner.EquipConfirms - tickedBefore;
        if (ticked > 0 && SelfTestRunner.CurrentRunId is { } run)
        {
            CantEquipGear.LastApiBuy = new CantEquipGear.ApiBuy(run, pick.ItemId, name, ticked);
            ctx.Note($"Emptor ticked the \"can't equip\" dialog for {name}: the gear test is covered.");
        }
    }

    /// <summary>Buy one cheap NQ stack of a sample item.</summary>
    /// <summary>What the gear test's pre-check found: the listing to buy (and the world, when not here), or why not.</summary>
    public sealed record GearPrecheck(string Answer, bool SwitchJobs, MarketListing? Pick, string? World);

    /// <summary>
    /// The gear test's pre-check, also run at "Run all allowed" and by the "Check gear test" button: which listed
    /// gear the current job can't wear, and whether one of those is listed cheap here (or, with moves, in the DC).
    /// </summary>
    public static async Task<GearPrecheck> CheckGearTest(long cap, bool moves, CancellationToken token)
    {
        var job = await Game(EquipRules.CurrentJob);
        if (job is not { } j)
            return new("Not logged in.", false, null, null);
        var (here, dc) = await Game(() => (Worlds.CurrentWorld()!, Worlds.CurrentWorld()!.DcName));
        var all = CantEquipGear.List.Select(g => g.Id).Distinct().ToList();
        var cant = await Game(() => all.Where(id => EquipRules.CantWear(j.JobId, j.Level, id)).ToHashSet());
        moves = moves && await Game(() => Lifestream.Available);

        // One small request for this world; the data centre only when nothing fits here and moves are allowed.
        // All six items in it, so a job that can wear the listed ones gets a switch suggestion.
        string? why = null;
        async Task<List<MarketListing>?> Fetch(string where)
        {
            var (data, refused) = await GearListings.Get(where, all, token);
            why = refused;
            return data?.Values.SelectMany(i => i.Listings).Where(l => !l.Hq && l.Quantity == 1 && l.UnitPrice * 1.05 <= cap).ToList();
        }
        GearPrecheck NoData(string where)
            => new($"{why ?? $"No listing data for {where}"}: the gear test can't look for listings.", false, null, null);
        MarketListing? Best(IEnumerable<MarketListing> ls)
            => ls.OrderBy(AgeBucket).ThenBy(l => l.UnitPrice).ThenByDescending(l => l.LastReviewUnixMs).FirstOrDefault();

        var listings = await Fetch(here.Name);
        if (listings is null)
            return NoData(here.Name);
        if (Best(listings.Where(l => cant.Contains(l.ItemId))) is { } mine)
            return new($"Ready: {await Game(() => ItemResolver.GetName(mine.ItemId))} for {mine.UnitPrice:N0} gil here; your {j.Job} can't wear it.", false, mine, null);
        var scope = here.Name;
        if (moves)
        {
            scope = dc;
            listings = await Fetch(dc);
            if (listings is null)
                return NoData(dc);
        }
        if (moves && Best(listings.Where(l => l.WorldId != here.Id && cant.Contains(l.ItemId))) is { } there)
        {
            var w = await Game(() => Worlds.ById(there.WorldId)?.Name ?? $"world {there.WorldId}");
            return new($"Ready: {await Game(() => ItemResolver.GetName(there.ItemId))} for {there.UnitPrice:N0} gil on {w}; your {j.Job} can't wear it.", false, there, w);
        }

        var listed = listings.Where(l => moves || l.WorldId == here.Id).Select(l => l.ItemId).Distinct().ToList();
        if (listed.Count == 0)
            return new($"No gear from the list is listed on {scope} under {cap:N0} gil: the gear test can't run now.", false, null, null);
        var unlocked = await Game(EquipRules.UnlockedJobs);
        var suggest = await Game(() => CantEquipGear.SuggestJob(unlocked, j.JobId, listed, EquipRules.CantWear));
        return suggest is null
            ? new($"Every cheap piece listed on {scope} fits all your levelled jobs: the gear test can't run now.", false, null, null)
            : new(CantEquipGear.SwitchMessage(suggest, j.Job), true, null, null);
    }

    private static async Task BuyCantEquipGear(TestContext ctx)
    {
        await RequireLoggedIn(ctx);
        if (await Game(() => Plugin.Instance.Orders.IsBusy || Plugin.Instance.Trips.IsBusy)) ctx.Skip("Something is already running.");
        if (CantEquipGear.CanReuse(CantEquipGear.LastApiBuy, SelfTestRunner.CurrentRunId))
        {
            ctx.Note($"The API buy already bought {CantEquipGear.LastApiBuy!.Name}, gear your job can't wear, and Emptor ticked the "
                     + "\"can't equip\" dialog: nothing more to buy.");
            return;
        }
        var cap = Config.SelfTestSpendCap;
        var moves = Config.SelfTestAllowMoves;
        var pre = await CheckGearTest(cap, moves, ctx.Token);
        ctx.Note($"Pre-check: {pre.Answer}");
        if (pre.Pick is not { } pick)
        {
            ctx.Skip(pre.Answer);
            return;
        }
        var (job, start) = await Game(() => (EquipRules.CurrentJob()!.Value, Worlds.CurrentWorld()!.Name));
        var name = await Game(() => ItemResolver.GetName(pick.ItemId));
        ctx.Note($"{name} is gear for {CantEquipGear.List.First(g => g.Id == pick.ItemId).Category}: your {job.Job} (level {job.Level}) can't wear it.");
        LogPick(ctx, "can't-equip gear", name, pick);
        var skipTravel = pre.World is null && await AtABoard(ctx);

        var (seenBefore, tickedBefore) = (MarketBuyRunner.EquipPromptsSeen, MarketBuyRunner.EquipConfirms);
        var (gilBefore, heldBefore) = await Game(() => (GameState.GetGil(), Inventory.Held(pick.ItemId)));
        string Order(long ceiling)
        {
            var o = new Dictionary<string, object> { ["totalGilBudget"] = cap, ["skipTravel"] = skipTravel };
            if (pre.World is not null)
                o["world"] = pre.World;
            o["items"] = new[] { new { itemId = pick.ItemId, quantity = 1, quality = "nq", overshoot = "skip", maxUnitPrice = ceiling } };
            return JsonSerializer.Serialize(o);
        }
        var e = await RunOrder(ctx, Order((long)Math.Ceiling(pick.UnitPrice * 1.15)), TimeSpan.FromMinutes(8));
        ctx.Equal("completed", Str(e, "state"), $"state ({Str(e, "message")})");
        if (BoardRetry(e.GetProperty("items")[0], cap, nqOnly: true) is { } retry)
        {
            ctx.Note($"{name}: retrying once at the board's cheapest, {retry.Price:N0} gil.");
            e = await RunOrder(ctx, Order(retry.Price), TimeSpan.FromMinutes(4));
            ctx.Equal("completed", Str(e, "state"), $"retry state ({Str(e, "message")})");
        }
        var item = e.GetProperty("items")[0];
        var bought = item.GetProperty("purchasedQuantity").GetInt32();
        var spent = e.GetProperty("totalGilSpent").GetInt64();
        var reason = Str(item, "stoppedReason");
        var (seen, ticked) = (MarketBuyRunner.EquipPromptsSeen - seenBefore, MarketBuyRunner.EquipConfirms - tickedBefore);
        var (gilAfter, heldAfter, dialogOpen) = await Game(() => (GameState.GetGil(), Inventory.Held(pick.ItemId), MarketBoardUi.GetYesNoState().Visible));
        ctx.Spent(spent);
        ctx.Check(spent <= cap, SpentText(spent, cap));
        ctx.Check(!dialogOpen, "no Yes/No dialog is left open");
        ctx.Detail($"equip dialogs seen {seen}, ticked {ticked}");
        if (seen > 0)
            ctx.Check(ticked > 0, $"{name}: the game asked \"You cannot currently equip this item\" and Emptor ticked its checkbox ({ticked} of {seen})");
        if (bought == 0)
        {
            // A refused prompt or an unclear result is the bug this test is for: it fails.
            if (reason is "PriceExceeded" or "NoListings" or "Overshoot")
                ctx.Warn($"{name}: nothing bought ({reason}): the listing was gone and the board had none within the limit.");
            else
                ctx.Check(false, $"{name}: nothing bought: {reason}");
        }
        else
        {
            ctx.Equal(1, bought, $"{name}: bought");
            ctx.Equal(heldBefore + 1, heldAfter, $"{name}: held after the buy");
            ctx.Note($"Bought 1 {name} for {spent:N0} gil.");
            CheckGil(ctx, gilBefore, gilAfter, spent, "the order");
            if (seen == 0)
                ctx.Warn($"{name} was bought, but the game didn't ask \"You cannot currently equip this item\": the dialog wasn't exercised.");
        }

        if (pre.World is not null)
        {
            var back = await RunOrder(ctx, JsonSerializer.Serialize(new { world = start, items = new[] { new { itemId = pick.ItemId, quantity = 0, maxUnitPrice = 1 } } }), TimeSpan.FromMinutes(8));
            ctx.Equal("completed", Str(back, "state"), $"back to {start} ({Str(back, "message")})");
        }
    }

    private static async Task BuySmallStack(TestContext ctx, long cap, bool skipTravel)
    {
        var ids = await SampleIds(ctx);
        var world = await Game(() => Worlds.CurrentWorld()!.Name);
        var pick = (await Listings(ctx, ids, world))
            .Where(l => !l.Hq && l.UnitPrice * l.Quantity * 1.05 <= cap)
            .OrderBy(AgeBucket).ThenBy(l => l.UnitPrice * l.Quantity).ThenByDescending(l => l.LastReviewUnixMs)
            .FirstOrDefault();
        if (pick is null) ctx.Skip($"No sample-item stack on {world} costs under {cap:N0} gil.");
        LogPick(ctx, "small stack", await Game(() => ItemResolver.GetName(pick!.ItemId)), pick!);

        var gilBefore = await Game(() => GameState.GetGil());
        var e = await RunOrder(ctx, JsonSerializer.Serialize(new
        {
            totalGilBudget = cap,
            skipTravel,
            items = new[]
            {
                new
                {
                    itemId = pick!.ItemId, quantity = pick.Quantity, quality = "nq", overshoot = "skip",
                    maxUnitPrice = (long)Math.Ceiling(pick.UnitPrice * 1.15),
                },
            },
        }), TimeSpan.FromMinutes(4));
        ctx.Equal("completed", Str(e, "state"), $"state ({Str(e, "message")})");
        if (BoardRetry(e.GetProperty("items")[0], cap, nqOnly: true) is { } retry)
        {
            // The board's cheapest stack, exactly: one purchase at most.
            ctx.Note($"Small stack: retrying once at the board's cheapest, {retry.Quantity} @ {retry.Price:N0} gil.");
            e = await RunOrder(ctx, JsonSerializer.Serialize(new
            {
                totalGilBudget = cap,
                skipTravel,
                items = new[] { new { itemId = pick.ItemId, quantity = retry.Quantity, quality = "nq", overshoot = "skip", maxUnitPrice = retry.Price } },
            }), TimeSpan.FromMinutes(4));
            ctx.Equal("completed", Str(e, "state"), $"retry state ({Str(e, "message")})");
        }
        var item = e.GetProperty("items")[0];
        var bought = item.GetProperty("purchasedQuantity").GetInt32();
        var spent = e.GetProperty("totalGilSpent").GetInt64();
        var reason = Str(item, "stoppedReason");
        ctx.Spent(spent);
        ctx.Check(spent <= cap, SpentText(spent, cap));
        if (bought == 0)
        {
            if (reason is "PriceExceeded" or "NoListings" or "Overshoot")
                ctx.Warn($"Nothing bought ({reason}): the Universalis listing was gone and the board had none within the limit.");
            else
                ctx.Check(false, $"Nothing bought: {reason}");
            return;
        }
        ctx.Note($"Bought {bought} for {spent:N0} gil.");
        CheckGil(ctx, gilBefore, await Game(() => GameState.GetGil()), spent, "the order");
    }

    /// <summary>Gil on hand fell by what the order or trip reports; on a trip teleport fees come on top.</summary>
    private static void CheckGil(TestContext ctx, long before, long after, long spent, string what, bool travelFees = false)
    {
        var fell = before - after;
        var slack = Math.Max(5, spent / 20);
        ctx.Note($"Gil {before:N0} -> {after:N0} (down {fell:N0}); {what} reports {spent:N0} on items.");
        if (fell < spent - slack || (!travelFees && fell > spent + slack))
            ctx.Warn($"Gil on hand fell by {fell:N0}, but {what} reports {spent:N0} on items.");
    }

    /// <summary>"Universalis is down (HTTP 502 Bad Gateway for Aether)" when Universalis itself failed in the last 10 minutes.</summary>
    private static string? UniversalisOutage()
        => UniversalisClient.LastOutage is { } o && DateTime.UtcNow - o.Utc < TimeSpan.FromMinutes(10)
            ? $"Universalis is down ({o.Cause})" : null;

    /// <summary>0 = reviewed in the last 6 h, 1 = in the last 24 h, 2 = older: fresh listings are still there.</summary>
    private static int AgeBucket(MarketListing l)
    {
        var hours = AgeHours(l);
        return hours < 6 ? 0 : hours < 24 ? 1 : 2;
    }

    private static double AgeHours(MarketListing l) => (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - l.LastReviewUnixMs) / 3_600_000.0;

    /// <summary>
    /// After a PriceExceeded with nothing bought: the board's own cheapest listing of the item (what the
    /// order read), when one stack of it fits the gil limit. Null when there's nothing to retry at.
    /// </summary>
    private static (long Price, int Quantity)? BoardRetry(JsonElement item, long cap, bool nqOnly)
    {
        if (Str(item, "stoppedReason") != "PriceExceeded" || item.GetProperty("purchasedQuantity").GetInt32() != 0)
            return null;
        if (!item.TryGetProperty("nextLowestUnitPrice", out var p) || !p.TryGetInt64(out var price) || price <= 0)
            return null;
        var qty = item.TryGetProperty("nextLowestQuantity", out var q) && q.TryGetInt32(out var n) && n > 0 ? n : 1;
        if (nqOnly && item.TryGetProperty("nextLowestHq", out var hq) && hq.ValueKind == JsonValueKind.True)
            return null;
        return price * qty * 1.05 <= cap ? (price, qty) : null;
    }

    private static void LogPick(TestContext ctx, string what, string name, MarketListing l)
        => ctx.Note($"Picked {what} from Universalis: {name}, world {l.WorldId}, {l.Quantity} @ {l.UnitPrice:N0}, "
                    + $"reviewed {(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - l.LastReviewUnixMs) / 60000.0:0} min ago.");
}
