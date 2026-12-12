using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Ipc;
using Emptor.Pricing;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Emptor.Tests.General;

/// <summary>Stands in for any Dalamud service interface; every call goes to <see cref="Handler"/>.</summary>
public class IpcFakeService : DispatchProxy
{
    internal Func<MethodInfo, object?[], object?> Handler { get; set; } = (_, _) => null;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var r = Handler(targetMethod!, args ?? Array.Empty<object?>());
        var t = targetMethod!.ReturnType;
        return r ?? (t.IsValueType && t != typeof(void) ? Activator.CreateInstance(t) : null);
    }

    internal static object Create(Type iface, Func<MethodInfo, object?[], object?> handler)
    {
        var p = DispatchProxy.Create(iface, typeof(IpcFakeService));
        ((IpcFakeService)p).Handler = handler;
        return p;
    }
}

/// <summary>One IPC gate Emptor asked the fake plugin interface for.</summary>
internal sealed class IpcGate
{
    public required string Name { get; init; }
    public required Type[] TypeArgs { get; init; }
    public Delegate? Func { get; set; }
    public Delegate? Action { get; set; }
    public bool Unregistered { get; set; }
    public List<object?[]> Sent { get; } = new();

    /// <summary>"Func&lt;string,string&gt;" for a registered function, "Action&lt;string&gt;" for a message-only gate.</summary>
    public string Signature
    {
        get
        {
            var names = TypeArgs.Select(Short).ToList();
            if (Func is not null)
                return $"Func<{string.Join(",", names)}>";
            if (Action is not null)
                return $"Action<{string.Join(",", names)}>";
            // A provider used only for SendMessage: the last type argument is its unused return.
            return $"Action<{string.Join(",", names.Take(Math.Max(1, names.Count - 1)))}>";
        }
    }

    private static string Short(Type t) => t == typeof(string) ? "string" : t == typeof(int) ? "int" : t == typeof(bool) ? "bool"
        : t == typeof(object) ? "object" : t.Name;
}

/// <summary>
/// Runs Emptor's IPC handlers outside the game: Dalamud services are DispatchProxy fakes, the World and Item
/// sheets are small tables. Compiled into the tests and (with EMPTOR_V5) into the golden generator built
/// against e6b2e88, so both sides run identical scenarios.
/// </summary>
internal static class IpcHarness
{
    public const string GoldenFile = "Emptor.Tests/Fixtures/ipc-v5-golden.json";

    public sealed record FakeWorld(uint Id, string Name, string Dc, uint Region, bool IsPublic = true);

    public static readonly FakeWorld[] WorldTable =
    {
        new(63, "Gilgamesh", "Aether", 2), new(40, "Jenova", "Aether", 2), new(73, "Adamantoise", "Aether", 2),
        new(78, "Behemoth", "Primal", 2), new(93, "Excalibur", "Primal", 2),
        new(91, "Balmung", "Crystal", 2), new(406, "Halicarnassus", "Dynamis", 2),
        new(39, "Omega", "Chaos", 3), new(80, "Cerberus", "Chaos", 3), new(33, "Twintania", "Light", 3), new(36, "Lich", "Light", 3),
        new(72, "Tonberry", "Elemental", 1), new(90, "Aegis", "Elemental", 1), new(43, "Alexander", "Gaia", 1),
        new(21, "Ravana", "Materia", 4), new(22, "Bismarck", "Materia", 4), new(86, "Sophia", "Materia", 4),
        new(3, "Cactuar", "Aether", 2, IsPublic: false), new(1, "Testworld", "Unreleased", 1, IsPublic: false),
    };

    // Non-ASCII and quote characters exercise the reply's JSON escaping.
    private static readonly string Accented = "Caf" + (char)0xE9 + " \"Cr" + (char)0xE8 + "me\"";

    public static readonly (uint Id, string Name, bool Marketable)[] ItemTable =
    {
        (1, "Gil", false), (2, "Fire Shard", true), (28, "Allagan Tomestone of Poetics", false),
        (5111, "Iron Ore", true), (5057, "Darksteel Ore", true), (44096, "Grade 8 Tincture of Strength", true),
        (4551, "Potion", true), (4552, "Potion", false), (7001, "Twin Ore", true), (7002, "Twin Ore", true),
        (8000, "Ul'dahn Ale", true), (9000, Accented, true), (12537, "Rarefied Ore", true),
    };

    private static readonly Dictionary<uint, string> RegionName = new()
    {
        [1] = "Japan", [2] = "North-America", [3] = "Europe", [4] = "Oceania",
    };

    private static uint homeId, currentId;
    private static Dictionary<string, IpcGate> gates = new();
    private static bool installed;
    private static readonly object InstallGate = new();

    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>Who is logged in: home and current world ids (0 = not logged in).</summary>
    public static void SetPlayer(uint home, uint current)
    {
        homeId = home;
        currentId = home == 0 ? 0 : current;
    }

    public static string WorldName(uint id) => WorldTable.First(w => w.Id == id).Name;

    /// <summary>Installs the fake services and tables. Idempotent; the plugin's own statics stay pointed at the fakes.</summary>
    public static void Install()
    {
        lock (InstallGate)
        {
            if (installed)
            {
                InstallTables();
                return;
            }
            InstallTables();

            SetService("Log", typeof(IPluginLog), (_, _) => null);
            SetService("Framework", typeof(IFramework), (_, _) => null);
            SetService("DataManager", typeof(IDataManager), (m, _) => throw new InvalidOperationException(
                $"IpcHarness: the code under test read the game's data ({m.Name}); give it an offline table instead."));
            var player = IpcFakeService.Create(typeof(IPlayerCharacter), (m, _) => m.Name switch
            {
                "get_HomeWorld" => new RowRef<World>(null, homeId),
                "get_CurrentWorld" => new RowRef<World>(null, currentId),
                _ => null,
            });
            SetService("ObjectTable", typeof(IObjectTable), (m, _) => m.Name == "get_LocalPlayer" && homeId != 0 ? player : null);
            SetService("PluginInterface", typeof(IDalamudPluginInterface), (m, a) =>
            {
                if (!m.Name.StartsWith("GetIpcProvider", StringComparison.Ordinal))
                    return null;
                var gate = new IpcGate { Name = (string)a[0]!, TypeArgs = m.ReturnType.GetGenericArguments() };
                gates[gate.Name] = gate;
                return IpcFakeService.Create(m.ReturnType, (gm, ga) =>
                {
                    switch (gm.Name)
                    {
                        case "RegisterFunc": gate.Func = (Delegate)ga[0]!; break;
                        case "RegisterAction": gate.Action = (Delegate)ga[0]!; break;
                        case "UnregisterFunc" or "UnregisterAction": gate.Unregistered = true; break;
                        case "SendMessage": gate.Sent.Add(ga); break;
                    }
                    return null;
                });
            });

            var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
            typeof(Plugin).GetField("<Configuration>k__BackingField", Any)!.SetValue(plugin, new Configuration());
            typeof(Plugin).GetProperty("Instance", Any)!.SetValue(null, plugin);
            installed = true;
        }
    }

    /// <summary>
    /// The World and Item tables. Set on every install call: the game-data tests clear the plugin's world
    /// cache when they finish, so a table set once would be gone for IPC tests that run after them.
    /// </summary>
    private static void InstallTables()
    {
        var byId = new Dictionary<uint, WorldInfo>();
        var byName = new Dictionary<string, WorldInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in WorldTable)
        {
            var info = new WorldInfo(w.Id, w.Name, w.Dc, w.Region, RegionName[w.Region], w.IsPublic);
            byId[w.Id] = info;
            if (w.IsPublic)
                byName[w.Name] = info;
        }
        typeof(Worlds).GetField("byName", Any)!.SetValue(null, byName);
        typeof(Worlds).GetField("byId", Any)!.SetValue(null, byId);
        typeof(ItemResolver).GetProperty("OfflineSheet", Any)!.SetValue(null, ItemTable.ToList());
    }

    private static void SetService(string property, Type iface, Func<MethodInfo, object?[], object?> handler)
        => typeof(Plugin).GetProperty(property, Any)!.SetValue(null, IpcFakeService.Create(iface, handler));

    public static Configuration Config
        => (Configuration)typeof(Plugin).GetProperty("Configuration", Any)!.GetValue(typeof(Plugin).GetProperty("Instance", Any)!.GetValue(null))!;

    /// <summary>A fresh EmptorIpc over a fresh queue, runner and price cache, built by its real constructor.</summary>
    public sealed class Env
    {
        public required EmptorIpc Ipc { get; init; }
        public required OrderQueue Queue { get; init; }
        public required MarketBuyRunner Runner { get; init; }
        public required PriceService Prices { get; init; }
        public required Dictionary<string, IpcGate> Gates { get; init; }

        public IpcGate Gate(string name) => Gates.TryGetValue(name, out var g)
            ? g
            : throw new InvalidOperationException($"no IPC gate named {name}; registered: {string.Join(", ", Gates.Keys)}");

        /// <summary>Calls a gate the way a caller would; an exception becomes "!throws Type".</summary>
        public string Call(string name, string? input)
        {
            var g = Gate(name);
            try
            {
                var d = g.Func ?? g.Action ?? throw new InvalidOperationException($"{name} has no registered handler");
                var r = d.Method.GetParameters().Length == 0 ? d.DynamicInvoke() : d.DynamicInvoke(input);
                return r switch
                {
                    null => "null",
                    bool b => b ? "true" : "false",
                    int i => i.ToString(CultureInfo.InvariantCulture),
                    string s => s,
                    _ => r.ToString() ?? "?",
                };
            }
            catch (TargetInvocationException ex)
            {
                return "!throws " + ex.InnerException!.GetType().FullName;
            }
        }

        public BuyOrder Add(BuyOrder o)
        {
            var byId = (ConcurrentDictionary<string, BuyOrder>)typeof(OrderQueue).GetField("byId", Any)!.GetValue(Queue)!;
            byId[o.OrderId] = o;
            return o;
        }

        /// <summary>The runner "is working on" this order (or nothing).</summary>
        public void SetActive(BuyOrder? o) => typeof(MarketBuyRunner).GetField("order", Any)!.SetValue(Runner, o);

        public void FinishOrder(BuyOrder o)
        {
            var d = (Delegate?)typeof(MarketBuyRunner).GetField("OrderFinished", Any)!.GetValue(Runner);
            d?.DynamicInvoke(o);
        }

        /// <summary>Puts prices for <paramref name="ids"/> in the cache under every key each scope resolves to for each target.</summary>
        public void CachePrices(IEnumerable<uint> ids, IEnumerable<string?> targets)
        {
            var cache = (ConcurrentDictionary<string, (DateTimeOffset Expiry, ItemPrices Data)>)typeof(PriceService).GetField("cache", Any)!.GetValue(Prices)!;
            var resolve = typeof(PriceService).GetMethod("ResolveScope")!;
            foreach (var scope in Enum.GetValues<PriceScope>())
            {
                foreach (var target in targets)
                {
                    var ps = resolve.GetParameters();
                    var args = new object?[ps.Length];
                    args[0] = scope;
                    args[1] = target;
                    for (var i = 6; i < ps.Length; i++)
                        args[i] = ps[i].Name == "legacy" ? true : ps[i].DefaultValue;
                    if (!(bool)resolve.Invoke(Prices, args)!)
                        continue;
                    var key = (string)args[3]!;
                    foreach (var id in ids)
                        cache[$"{id}|{scope}|{key}"] = (DateTimeOffset.MaxValue, FixturePrices(id, scope, (string)args[2]!));
                }
            }
        }
    }

    /// <param name="cheapest">The listings source for GetCheapestPerWorld; by default one that never fetches (stays pending).</param>
    public static Env NewEnv(CheapestListingsService? cheapest = null)
    {
        Install();
        gates = new Dictionary<string, IpcGate>();
        var runner = (MarketBuyRunner)RuntimeHelpers.GetUninitializedObject(typeof(MarketBuyRunner));
        var queue = new OrderQueue(runner);
        var prices = new PriceService();
        // A cancelled token makes every background Universalis fetch a no-op: no network, items stay pending.
        ((CancellationTokenSource)typeof(PriceService).GetField("cts", Any)!.GetValue(prices)!).Cancel();
#if EMPTOR_V5
        var ipc = new EmptorIpc(queue, runner, prices);
#else
        var planner = (TripPlanningService)RuntimeHelpers.GetUninitializedObject(typeof(TripPlanningService));
        var trips = new TripRunner(queue, planner, (ListingService)RuntimeHelpers.GetUninitializedObject(typeof(ListingService)));
        var ipc = new EmptorIpc(queue, runner, prices, planner, trips, cheapest ?? OfflineCheapest());
#endif
        return new Env { Ipc = ipc, Queue = queue, Runner = runner, Prices = prices, Gates = gates };
    }

#if !EMPTOR_V5
    private static CheapestListingsService OfflineCheapest()
    {
        var svc = new CheapestListingsService();
        var listings = typeof(CheapestListingsService).GetField("listings", Any)!.GetValue(svc)!;
        ((CancellationTokenSource)typeof(ListingService).GetField("cts", Any)!.GetValue(listings)!).Cancel();
        return svc;
    }
#endif

    private static ItemPrices FixturePrices(uint id, PriceScope scope, string display)
    {
        var name = ItemTable.First(i => i.Id == id).Name;
        var p = new ItemPrices { ItemId = id, ItemName = name, Scope = scope.ToString().ToLowerInvariant(), FetchedUnixMs = 1748736000000L + id };
        if (id == 12537)
        {
            p.Error = "No market data for this item at that scope.";
            return p;
        }
        p.Levels.Add(new LevelPrices
        {
            Level = scope.ToString().ToLowerInvariant(),
            Location = display,
            Nq = new QualityPrices
            {
                MinListing = new PricePoint { Price = 480 + id % 7, World = "Gilgamesh", UnixMs = 1748700000000L, Age = "2h ago" },
                RecentPurchase = new PricePoint { Price = 500, World = "Jenova", UnixMs = 1748735000000L, Age = "18m ago" },
                AverageSalePrice = 512.4 + id / 1000.0,
                DailySaleVelocity = 37.125,
            },
            Hq = new QualityPrices { AverageSalePrice = 1e-7, DailySaleVelocity = 123456789.5 },
        });
        return p;
    }

    // ---- scenarios -------------------------------------------------------------------------------------------

    public sealed record Step(string Scenario, string Call, string? Input, string Reply, string? Parsed);

    /// <summary>Every v5 IPC call over a broad input set, in a fixed order. Replies are normalised (ids, "now").</summary>
    public static List<Step> RunAll()
    {
        var steps = new List<Step>();
        Static(steps);
        Reachable(steps);
        Submit(steps);
        GetOrders(steps);
        Cancel(steps);
        Completed(steps);
        Prices(steps);
        return steps;
    }

    private static void Record(List<Step> steps, Env env, string scenario, string call, string? input, string? parsed = null)
        => steps.Add(new Step(scenario, call, input, Normalise(env.Call(call, input)), parsed));

    private static void Static(List<Step> steps)
    {
        SetPlayer(0, 0);
        var env = NewEnv();
        Record(steps, env, "static", "Emptor.ApiVersion", null);
        Record(steps, env, "static", "Emptor.IsBusy", null);
        Record(steps, env, "static", "Emptor.GetCities", null);
        SetPlayer(63, 63);
        Record(steps, env, "static/logged in", "Emptor.GetCities", null);
    }

    private static void Reachable(List<Step> steps)
    {
        var env = NewEnv();
        SetPlayer(0, 0);
        Record(steps, env, "reachable/not logged in", "Emptor.GetReachableWorlds", null);
        foreach (var home in WorldTable.Where(w => w.IsPublic))
        {
            foreach (var cur in new[] { home.Id, 39u, 21u, 72u, 3u })
            {
                SetPlayer(home.Id, cur);
                Record(steps, env, $"reachable/home={home.Name} current={cur}", "Emptor.GetReachableWorlds", null);
            }
        }
    }

    /// <summary>SubmitOrder bodies: valid, invalid and edge inputs, plus the LootGoblin request and omitted-field defaults.</summary>
    public static IEnumerable<string> SubmitInputs()
    {
        yield return "";
        yield return "{";
        yield return "null";
        yield return "[]";
        yield return "42";
        yield return "\"text\"";
        yield return "{}";
        yield return "{\"items\":null}";
        yield return "{\"items\":[]}";
        yield return "{\"items\":5}";
        yield return "{\"items\":[{}]}";
        yield return "{\"items\":[{\"itemId\":-1}]}";
        yield return "{\"items\":[{\"itemId\":5111,\"quantity\":1.5}]}";
        yield return "{\"items\":[{\"itemId\":\"5111\"}]}";
        yield return "{\"totalGilBudget\":\"lots\",\"items\":[{\"itemId\":5111}]}";
        yield return "{\"skipTravel\":\"yes\",\"items\":[{\"itemId\":5111}]}";
        yield return "{\"ItemS\":[{\"ItemId\":5111}]}";
        yield return "{\"items\":[{\"ItemId\":5111,\"Quantity\":3}]}";
        foreach (var item in new[]
        {
            "{\"itemId\":5111}", "{\"itemId\":5111,\"quantity\":3,\"maxUnitPrice\":120}",
            "{\"itemName\":\"Iron Ore\",\"quantity\":2}", "{\"itemName\":\"  iron ORE \"}", "{\"itemName\":\"Iron\"}",
            "{\"itemName\":\"Twin Ore\"}", "{\"itemName\":\"Potion\"}", "{\"itemName\":\"Gil\"}", "{\"itemId\":1}",
            "{\"itemId\":28}", "{\"itemId\":999999}", "{\"itemId\":0}", "{\"itemId\":0,\"itemName\":\"Darksteel Ore\"}",
            "{\"itemId\":5111,\"itemName\":\"Darksteel Ore\"}", "{\"itemName\":\"\"}", "{\"itemName\":\"   \"}",
            "{\"itemName\":null,\"itemId\":null}", "{\"itemName\":\"Ul'dahn Ale\"}", "{\"itemName\":" + JsonSerializer.Serialize(Accented) + "}",
            "{\"itemName\":\"<script>&amp;\"}", "{\"itemId\":5111,\"maxUnitPrice\":-1}", "{\"itemId\":5111,\"quantity\":-1}",
            "{\"itemId\":5111,\"quantity\":0}", "{\"itemId\":5111,\"maxUnitPrice\":9223372036854775807,\"quantity\":2147483647}",
            "{\"itemId\":4294967295}", "{\"itemId\":5111,\"quality\":\"HQ\"}", "{\"itemId\":5111,\"quality\":\"nq\"}",
            "{\"itemId\":5111,\"quality\":\"Either\"}", "{\"itemId\":5111,\"quality\":\"best\"}", "{\"itemId\":5111,\"quality\":null}",
            "{\"itemId\":5111,\"overshoot\":\"Limit\",\"overshootLimitPercent\":40}", "{\"itemId\":5111,\"overshoot\":\"skip\"}",
            "{\"itemId\":5111,\"overshoot\":\"ALLOW\"}", "{\"itemId\":5111,\"overshoot\":\"never\"}",
            "{\"itemId\":5111,\"overshoot\":\"limit\",\"overshootLimitPercent\":-5}", "{\"itemId\":5111,\"overshootLimitPercent\":null}",
        })
        {
            yield return "{\"items\":[" + item + "]}";
        }
        yield return "{\"items\":[{\"itemId\":5111},{\"itemName\":\"Nope\"}]}";
        yield return "{\"items\":[{\"itemId\":5111},{\"itemId\":28}]}";
        yield return "{\"items\":[{\"itemId\":5111},{\"itemId\":5057,\"quantity\":-2}]}";
        yield return "{\"clientRequestId\":\"abc-123\",\"totalGilBudget\":5000000,\"skipTravel\":true,\"returnToHomeWorld\":true,\"items\":[{\"itemId\":44096,\"quantity\":20,\"maxUnitPrice\":90000}]}";
        yield return "{\"clientRequestId\":\"\",\"totalGilBudget\":0,\"items\":[{\"itemId\":2}]}";
        yield return "{\"totalGilBudget\":-5,\"items\":[{\"itemId\":2}]}";
        yield return "{\"unknownField\":{\"x\":[1,2]},\"items\":[{\"itemId\":2,\"extra\":true}]}";
        foreach (var city in new[] { "kugane", "Kugane", " KUGANE ", "Ul'dah", "uldah", "the jeweled crozier", "old sharlayan", "ishgard",
                     "tulliyollal", "the crystarium markets", "Atlantis", "", "   ", "lim" })
            yield return "{\"city\":" + JsonSerializer.Serialize(city) + ",\"items\":[{\"itemId\":5111}]}";
        foreach (var world in new[] { "Gilgamesh", "gilgamesh", " Jenova ", "Behemoth", "Halicarnassus", "Omega", "Twintania", "Tonberry",
                     "Ravana", "Sophia", "63", "39", "21", "3", "1", "0", "Cactuar", "Testworld", "Atlantis", "", "  " })
            yield return "{\"world\":" + JsonSerializer.Serialize(world) + ",\"items\":[{\"itemId\":5111}]}";
        yield return "{\"world\":\"Omega\",\"city\":\"Atlantis\",\"items\":[{\"itemId\":5111}]}";
        yield return "{\"world\":\"Atlantis\",\"items\":[{\"itemName\":\"Nope\"}]}";
        yield return "{\"world\":\"Jenova\",\"city\":\"limsa\",\"returnToHomeWorld\":false,\"items\":[]}";

        // LootGoblin's request (what it sends today) and its omitted-field variants.
        foreach (var budget in new[] { 0L, 1L, 25000L, 1999999L, 9223372036854775807L })
        {
            foreach (var (id, max) in new[] { (5111u, 150L), (44096u, 90000L), (2u, 1L), (28u, 10L) })
            {
                yield return "{\"totalGilBudget\":" + budget.ToString(CultureInfo.InvariantCulture) + ",\"items\":[{\"itemId\":" + id.ToString(CultureInfo.InvariantCulture)
                    + ",\"maxUnitPrice\":" + max.ToString(CultureInfo.InvariantCulture) + ",\"quantity\":1,\"quality\":\"either\",\"overshoot\":\"skip\"}]}";
            }
        }
        yield return "{\"items\":[{\"itemId\":5111,\"maxUnitPrice\":150,\"quantity\":1,\"quality\":\"either\",\"overshoot\":\"skip\"}]}";
        yield return "{\"totalGilBudget\":25000,\"items\":[{\"itemId\":5111,\"quantity\":1,\"quality\":\"either\",\"overshoot\":\"skip\"}]}";
        yield return "{\"totalGilBudget\":25000,\"items\":[{\"itemId\":5111,\"maxUnitPrice\":150,\"quality\":\"either\",\"overshoot\":\"skip\"}]}";
        yield return "{\"totalGilBudget\":25000,\"items\":[{\"itemId\":5111,\"maxUnitPrice\":150,\"quantity\":1,\"overshoot\":\"skip\"}]}";
        yield return "{\"totalGilBudget\":25000,\"items\":[{\"itemId\":5111,\"maxUnitPrice\":150,\"quantity\":1,\"quality\":\"either\"}]}";
        yield return "{\"totalGilBudget\":25000,\"items\":[{\"itemId\":5111}]}";
    }

    private static void Submit(List<Step> steps)
    {
        foreach (var (home, cur) in new[] { (63u, 63u), (63u, 39u), (39u, 39u), (72u, 72u), (21u, 21u), (0u, 0u) })
        {
            var env = NewEnv();
            SetPlayer(home, cur);
            var scenario = home == 0 ? "submit/not logged in" : $"submit/home={WorldName(home)} current={WorldName(cur)}";
            foreach (var input in SubmitInputs())
            {
                var reply = env.Call("Emptor.SubmitOrder", input);
                string? parsed = null;
                if (TryOrderId(reply) is { } id && env.Queue.Get(id) is { } order)
                    parsed = Parsed(order.Request);
                steps.Add(new Step(scenario, "Emptor.SubmitOrder", input, Normalise(reply), parsed));
            }
        }
    }

    public static string? TryOrderId(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("orderId", out var id) ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What the order will act on: the request SubmitOrder built, in v5 terms.</summary>
    public static string Parsed(BuyRequest r) => JsonSerializer.Serialize(new
    {
        r.ClientRequestId, r.TotalGilBudget, r.SkipTravel, r.City, r.World, r.ReturnToHomeWorld,
        Items = r.Items.Select(i => new
        {
            i.ItemId, i.ItemName, i.MaxUnitPrice, i.Quantity, Quality = i.Quality.ToString(), Overshoot = i.Overshoot.ToString(), i.OvershootLimitPercent,
        }).ToList(),
    });

    /// <summary>v0.2.14.0's StopReason names (a value added later gets its own cases in the current-code tests).</summary>
    public static readonly string[] V5StopReasons =
    {
        "None", "QuantityMet", "PriceExceeded", "NoListings", "BudgetExceeded", "Overshoot", "PromptMismatch", "Blocked",
        "Cancelled", "Indeterminate", "ItemUnresolved", "OpenFailed", "SearchFailed", "NoBoardInZone", "TravelFailed",
    };

    public static readonly string[] V5OrderStates = { "Queued", "Running", "Completed", "Cancelled", "Rejected", "Failed" };

    /// <summary>A finished-looking order with deterministic contents.</summary>
    public static BuyOrder FixtureOrder(string id, string state, int seed, IReadOnlyList<string> reasons)
    {
        var rng = new Random(seed);
        var o = new BuyOrder
        {
            ClientRequestId = seed % 3 == 0 ? null : $"client-{seed}",
            State = Enum.Parse<OrderState>(state),
            Message = seed % 4 == 0 ? string.Empty : $"Fixture message {seed} - \"quoted\" & <tag> " + (char)0x2014,
            StartedUtc = seed % 5 == 0 ? null : new DateTime(2025, 6, 1, 12, 0, seed % 60, DateTimeKind.Utc).AddTicks(seed * 1234567L),
            FinishedUtc = seed % 2 == 0 ? null : new DateTime(2025, 6, 1, 12, 30, 0, DateTimeKind.Unspecified),
            TotalGilSpent = rng.NextInt64(0, 10_000_000),
            TotalGilBudget = seed % 3 == 1 ? 0 : rng.NextInt64(1, 50_000_000),
            Request = new BuyRequest { City = seed % 4 == 1 ? "kugane" : null, World = seed % 3 == 2 ? "Jenova" : null },
        };
        typeof(BuyOrder).GetField("<OrderId>k__BackingField", Any)!.SetValue(o, id);
        foreach (var reason in reasons)
        {
            var item = ItemTable[rng.Next(ItemTable.Length)];
            var r = new BuyItemResult
            {
                ItemId = item.Id,
                ItemName = item.Name,
                RequestedQuantity = rng.Next(0, 1000),
                PurchasedQuantity = rng.Next(0, 1000),
                TotalGilSpent = rng.NextInt64(0, 5_000_000),
                ListingsExhausted = rng.Next(2) == 0,
                StoppedReason = Enum.Parse<StopReason>(reason),
            };
            for (var p = rng.Next(0, 4); p > 0; p--)
            {
                r.Purchases.Add(new PurchaseRecord
                {
                    UnitPrice = rng.NextInt64(1, 1_000_000), Quantity = rng.Next(1, 999), Hq = rng.Next(2) == 0,
                    TotalGil = rng.NextInt64(1, 9_000_000), RetainerId = rng.Next(3) == 0 ? string.Empty : rng.NextInt64().ToString("x16", CultureInfo.InvariantCulture),
                });
            }
            if (rng.Next(3) > 0)
            {
                r.NextLowestUnitPrice = rng.NextInt64(1, 100000);
                r.NextLowestQuantity = rng.Next(1, 99);
                r.NextLowestHq = rng.Next(2) == 0;
            }
            if (rng.Next(3) == 0)
            {
                r.AvailableListings = new List<PurchaseRecord>();
                for (var p = rng.Next(0, 3); p > 0; p--)
                    r.AvailableListings.Add(new PurchaseRecord { UnitPrice = rng.Next(1, 999), Quantity = rng.Next(1, 99), Hq = rng.Next(2) == 0, TotalGil = rng.Next(1, 99999), RetainerId = "hidden" });
            }
            o.Items.Add(r);
        }
        return o;
    }

    private static void GetOrders(List<Step> steps)
    {
        var env = NewEnv();
        SetPlayer(63, 63);
        var ids = new List<string>();
        var seed = 1;
        foreach (var state in V5OrderStates)
        {
            for (var k = 0; k < 3; k++, seed++)
            {
                var reasons = V5StopReasons.Skip((seed * 4) % V5StopReasons.Length).Concat(V5StopReasons).Take(k * 3).ToList();
                ids.Add(env.Add(FixtureOrder($"fixture{seed:D2}{state.ToLowerInvariant()}", state, seed, reasons)).OrderId);
            }
        }
        ids.Add(env.Add(FixtureOrder("allreasons", "Completed", 99, V5StopReasons)).OrderId);
        foreach (var id in ids)
            Record(steps, env, "getorder", "Emptor.GetOrder", id);
        foreach (var id in new[] { "nope", "", " ", "ALLREASONS", "allreasons ", "fixture01queued\0", "'; DROP TABLE", null })
            Record(steps, env, "getorder/unknown", "Emptor.GetOrder", id);
    }

    private static void Cancel(List<Step> steps)
    {
        var env = NewEnv();
        SetPlayer(63, 63);
        var queued = env.Add(FixtureOrder("queuedone", "Queued", 7, new[] { "None" }));
        env.Add(FixtureOrder("doneone", "Completed", 8, new[] { "QuantityMet" }));
        var running = env.Add(FixtureOrder("runningone", "Running", 9, new[] { "None", "None" }));
        Record(steps, env, "cancel", "Emptor.IsBusy", null);
        Record(steps, env, "cancel", "Emptor.CancelOrder", "nope");
        Record(steps, env, "cancel", "Emptor.CancelOrder", "");
        Record(steps, env, "cancel", "Emptor.CancelOrder", null);
        Record(steps, env, "cancel", "Emptor.CancelOrder", "doneone");
        Record(steps, env, "cancel", "Emptor.CancelOrder", "QUEUEDONE");
        Record(steps, env, "cancel", "Emptor.CancelOrder", queued.OrderId);
        Record(steps, env, "cancel", "Emptor.GetOrder", queued.OrderId);
        Record(steps, env, "cancel", "Emptor.CancelOrder", queued.OrderId);
        env.SetActive(running);
        Record(steps, env, "cancel/active", "Emptor.IsBusy", null);
        Record(steps, env, "cancel/active", "Emptor.CancelOrder", running.OrderId);
        steps.Add(new Step("cancel/active", "runner.CancelRequested", running.OrderId, running.CancelRequested ? "true" : "false", null));
        Record(steps, env, "cancel/active", "Emptor.GetOrder", running.OrderId);
        Record(steps, env, "cancel/active", "Emptor.CancelOrder", running.OrderId);
        var sid = TryOrderId(env.Call("Emptor.SubmitOrder", "{\"items\":[{\"itemId\":5111}]}"))!;
        steps.Add(new Step("cancel/submitted", "Emptor.CancelOrder", "<submitted order>", env.Call("Emptor.CancelOrder", sid), null));
        steps.Add(new Step("cancel/submitted", "Emptor.GetOrder", "<submitted order>", Normalise(env.Call("Emptor.GetOrder", sid)), null));
        env.SetActive(null);
        Record(steps, env, "cancel/idle", "Emptor.IsBusy", null);
    }

    private static void Completed(List<Step> steps)
    {
        var env = NewEnv();
        SetPlayer(63, 63);
        var gate = env.Gate("Emptor.OrderCompleted");
        foreach (var state in V5OrderStates)
        {
            var o = FixtureOrder("finished" + state.ToLowerInvariant(), state, state.Length, new[] { "QuantityMet" });
            gate.Sent.Clear();
            env.FinishOrder(o);
            var sent = string.Join("|", gate.Sent.Select(a => string.Join(",", a.Select(x => x?.ToString() ?? "null"))));
            steps.Add(new Step("completed", "Emptor.OrderCompleted", o.OrderId, $"sent {gate.Sent.Count}: {sent}", null));
            Record(steps, env, "completed", "Emptor.GetOrder", o.OrderId);
        }
    }

    public static IEnumerable<string> PriceInputs()
    {
        foreach (var bad in new[] { "", "{oops", "null", "[]", "{}", "{\"items\":[]}", "{\"items\":null}", "{\"items\":[{\"itemId\":-3}]}",
                     "{\"items\":[{\"itemId\":1}]}", "{\"items\":[{\"itemName\":\"Gil\"}]}", "{\"items\":[{\"itemName\":\"Nope\"}]}",
                     "{\"items\":[{}]}", "{\"items\":[{\"itemId\":5111},{\"itemId\":28}]}", "{\"items\":[{\"itemName\":\"Twin Ore\"}]}" })
            yield return bad;
        const string items = "\"items\":[{\"itemId\":5111},{\"itemName\":\"darksteel ore\"},{\"itemId\":2},{\"itemId\":5111},{\"itemId\":12537},{\"itemId\":44096}]";
        foreach (var scope in new[] { null, "world", "World", " world ", "datacenter", "dc", "DC", "region", "reachable", "all", "garbage", "" })
        {
            foreach (var target in new[] { null, "Gilgamesh", "gilgamesh", "63", "39", "Aether", "aether", "Materia", "Nowhere",
                         "North-America", "na", "eu", "oce", "japan", "" })
            {
                var parts = new List<string>();
                if (scope is not null)
                    parts.Add("\"scope\":" + JsonSerializer.Serialize(scope));
                if (target is not null)
                    parts.Add("\"target\":" + JsonSerializer.Serialize(target));
                parts.Add(items);
                yield return "{" + string.Join(",", parts) + "}";
            }
        }
        yield return "{\"scope\":\"world\",\"refresh\":true," + items + "}";
        yield return "{\"scope\":\"reachable\",\"refresh\":false,\"items\":[{\"itemId\":5111}]}";
        yield return "{\"items\":[{\"itemId\":4551},{\"itemName\":\"Ul'dahn Ale\"}]}";
    }

    private static void Prices(List<Step> steps)
    {
        foreach (var (home, cur, scope) in new[] { (63u, 63u, PriceScope.Datacenter), (63u, 39u, PriceScope.Reachable), (21u, 21u, PriceScope.World),
                     (72u, 72u, PriceScope.Region), (0u, 0u, PriceScope.Datacenter), (0u, 0u, PriceScope.Reachable) })
        {
            var env = NewEnv();
            SetPlayer(home, cur);
            var before = Config.DefaultPriceScope;
            Config.DefaultPriceScope = scope;
            try
            {
                var targets = new List<string?> { null, "" };
                targets.AddRange(WorldTable.Select(w => w.Name));
                targets.AddRange(WorldTable.Select(w => w.Id.ToString(CultureInfo.InvariantCulture)));
                targets.AddRange(WorldTable.Select(w => w.Dc).Distinct());
                targets.AddRange(new[] { "aether", "North-America", "na", "eu", "oce", "japan", "Europe", "Oceania", "Japan", "Nowhere" });
                env.CachePrices(new[] { 5111u, 2u, 12537u }, targets);
                var scenario = home == 0 ? $"prices/not logged in default={scope}" : $"prices/home={WorldName(home)} current={WorldName(cur)} default={scope}";
                foreach (var input in PriceInputs())
                    Record(steps, env, scenario, "Emptor.LookupPrices", input);
            }
            finally
            {
                Config.DefaultPriceScope = before;
            }
        }
    }

    private static readonly Regex Guid32 = new("\"[0-9a-f]{32}\"", RegexOptions.CultureInvariant);
    private static readonly Regex IsoTime = new("\"(\\d{4}-\\d{2}-\\d{2}T[0-9:.]+Z?)\"", RegexOptions.CultureInvariant);

    /// <summary>Random order ids become "&lt;guid&gt;"; a timestamp within a day of now (a cancel's finish time) becomes "&lt;now&gt;".</summary>
    public static string Normalise(string reply)
    {
        var s = Guid32.Replace(reply, "\"<guid>\"");
        return IsoTime.Replace(s, m => DateTime.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            && Math.Abs((DateTime.UtcNow - t).TotalDays) < 1 ? "\"<now>\"" : m.Value);
    }

    // ---- registrations and enums ---------------------------------------------------------------------------

    /// <summary>Every gate the constructor asked for: name and signature.</summary>
    public static List<(string Name, string Signature)> Registrations()
    {
        var env = NewEnv();
        return env.Gates.Values.Select(g => (g.Name, g.Signature)).OrderBy(g => g.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>Every public enum in the plugin assembly: full name to (name, value) in declaration order.</summary>
    public static SortedDictionary<string, List<(string Name, long Value)>> PublicEnums()
    {
        var result = new SortedDictionary<string, List<(string, long)>>(StringComparer.Ordinal);
        foreach (var t in typeof(EmptorIpc).Assembly.GetTypes().Where(t => t.IsEnum && (t.IsPublic || t.IsNestedPublic && t.DeclaringType!.IsPublic)))
        {
            result[t.FullName!] = t.GetFields(BindingFlags.Public | BindingFlags.Static)
                .OrderBy(f => f.MetadataToken)
                .Select(f => (f.Name, Convert.ToInt64(f.GetRawConstantValue(), CultureInfo.InvariantCulture)))
                .ToList();
        }
        return result;
    }

    /// <summary>The fixture file: the gate registrations, the public enums, every scenario step.</summary>
    public static string GenerateGolden(string source)
    {
        var prev = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var steps = RunAll();
            // Inputs and replies repeat a lot (rejections, prices); steps point into one table of texts.
            var texts = steps.SelectMany(st => new[] { st.Input, st.Reply, st.Parsed }).OfType<string>().Distinct().ToList();
            var index = texts.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i);
            int? At(string? t) => t is null ? null : index[t];
            var doc = new Dictionary<string, object?>
            {
                ["generatedFrom"] = source,
                ["how"] = "IpcHarness compiled with EMPTOR_V5 against `git archive e6b2e88` (Release), plus the ItemResolver.OfflineSheet seam.",
                ["gates"] = Registrations().Select(g => new Dictionary<string, string> { ["name"] = g.Name, ["signature"] = g.Signature }).ToList(),
                ["enums"] = PublicEnums().ToDictionary(e => e.Key, e => e.Value.Select(v => new object[] { v.Name, v.Value }).ToList()),
                ["texts"] = texts,
                ["steps"] = "STEPS",
            };
            // One step per line: [scenario, call, input, reply, parsed] with texts as indexes.
            var lines = steps.Select(st => "    " + JsonSerializer.Serialize(new object?[] { st.Scenario, st.Call, At(st.Input), At(st.Reply), At(st.Parsed) }));
            return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true })
                .Replace("\"STEPS\"", "[\n" + string.Join(",\n", lines) + "\n  ]", StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }
}
