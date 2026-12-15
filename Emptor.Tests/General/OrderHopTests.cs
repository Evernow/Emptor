using System.Reflection;
using System.Text.Json;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>World hops: every kind of order leaves from the city's World Visit aetheryte, never via Lifestream's gateway.</summary>
internal static class OrderHopTests
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Order hops", "Every order with a world walks to the World Visit aetheryte first", ctx =>
        {
            var n = 0;
            foreach (var world in new[] { null, "", "  ", "Balmung", "91" })
                foreach (var skip in new[] { false, true })
                    foreach (var v5 in new[] { false, true })
                        foreach (var cheapest in new[] { false, true })
                            foreach (var city in new[] { null, "limsa", "kugane" })
                            {
                                var r = new BuyRequest { World = world, SkipTravel = skip, V5WorldRule = v5, CheapestBoard = cheapest, City = city };
                                var hops = !skip && !string.IsNullOrWhiteSpace(world);
                                ctx.Check(MarketBuyRunner.UsesGatewayDetour(r) == hops,
                                    $"world={world ?? "null"} skipTravel={skip} v5={v5} cheapestBoard={cheapest} city={city ?? "null"}: "
                                    + (hops ? "the hop leaves via Lifestream's gateway setting" : "a detour without a hop"));
                                n++;
                            }
            ctx.Note($"{n} request shapes.");
        });

        foreach (var t in V8Tests())
            yield return t;

        yield return GeneralTests.T("Order hops", "The runner starts a gateway detour only through UsesGatewayDetour", ctx =>
        {
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            var detour = typeof(MarketBuyRunner).GetMethod("StartGatewayDetour", Any)!;
            var rule = typeof(MarketBuyRunner).GetMethod(nameof(MarketBuyRunner.UsesGatewayDetour), Any)!;
            var callers = IlMethod.AllMethods(typeof(MarketBuyRunner).Assembly).Where(m => Calls(m).Contains(detour)).ToList();
            ctx.Check(callers.Count > 0, "nothing starts a gateway detour");
            foreach (var m in callers)
            {
                ctx.Check(Calls(m).Contains(rule), $"{IlMethod.Name(m)} starts a gateway detour without asking UsesGatewayDetour");
            }
        });
    }

    private static IEnumerable<SelfTest> V8Tests()
    {
        const string A = "API 8";
        yield return GeneralTests.T(A, "failureReason is set exactly when an order failed before reaching its world", ctx =>
        {
            var kinds = new TravelFailure?[] { null }.Concat(Enum.GetValues<TravelFailure>().Cast<TravelFailure?>()).ToList();
            foreach (var state in Enum.GetValues<OrderState>())
                foreach (var hops in new[] { false, true })
                    foreach (var arrived in new[] { false, true })
                        foreach (var kind in kinds)
                        {
                            var got = MarketBuyRunner.FailureReasonFor(state, hops, arrived, kind);
                            var before = state == OrderState.Failed && hops && !arrived;
                            ctx.Equal(before, got is not null, $"{state} hops={hops} arrived={arrived} kind={kind}: reason present");
                            if (before)
                                ctx.Equal(kind ?? TravelFailure.TravelFailed, got!.Value, $"{state} kind={kind}: reason");
                        }

            // The runner records it in FinishOrder, through that rule.
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            var finish = typeof(MarketBuyRunner).GetMethod("FinishOrder", Any)!;
            ctx.Check(Calls(finish).Contains(typeof(MarketBuyRunner).GetMethod(nameof(MarketBuyRunner.FailureReasonFor))!),
                "FinishOrder doesn't set failureReason through FailureReasonFor");

            // Replies: the camelCase value when set, no key otherwise; every value is distinct.
            var env = IpcHarness.NewEnv();
            IpcHarness.SetPlayer(63, 63);
            var seen = new HashSet<string>();
            foreach (var state in Enum.GetNames<OrderState>())
                foreach (var kind in kinds)
                {
                    var id = $"v8-{state}-{kind}";
                    var o = IpcHarness.FixtureOrder(id, state, 7, new[] { "TravelFailed" });
                    o.FailureReason = kind;
                    env.Add(o);
                    var reply = IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", id));
                    ctx.Equal(kind is not null, reply.Has("failureReason"), $"{id}: failureReason key");
                    if (kind is { } k)
                    {
                        var v = reply.Str("failureReason");
                        ctx.Equal(JsonNamingPolicy.CamelCase.ConvertName(k.ToString()), v, $"{id}: spelling");
                        seen.Add(v);
                    }
                }
            ctx.Equal(Enum.GetValues<TravelFailure>().Length, seen.Count, "distinct failureReason values");
        }, "Every order state x world hop x arrived x failure kind; GetOrder replies for each.");

        yield return GeneralTests.T(A, "SubmitTravel accepts exactly the worlds the character can travel to", ctx =>
        {
            var inputs = new List<string?> { null, "", "  ", "Atlantis", "0", "-1", "Gilgamesh Gilgamesh" };
            foreach (var w in IpcHarness.WorldTable)
                inputs.AddRange(new[] { w.Name, w.Name.ToLowerInvariant(), $"  {w.Name.ToUpperInvariant()} ", w.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            var bodies = new List<(string Body, string? World)> { ("", null), ("{", null), ("null", null), ("[]", null), ("42", null), ("{\"world\":5}", null) };
            foreach (var w in inputs)
                bodies.Add((JsonSerializer.Serialize(new { world = w, clientRequestId = "lg-1", items = new[] { new { itemId = 5111 } } }), w));
            var players = new[] { (0u, 0u), (63u, 63u), (63u, 39u), (39u, 39u), (72u, 72u), (21u, 21u) };
            var accepted = 0;
            foreach (var (home, cur) in players)
            {
                var env = IpcHarness.NewEnv();
                IpcHarness.SetPlayer(home, cur);
                var homeRegion = home == 0 ? 0u : IpcHarness.WorldTable.First(w => w.Id == home).Region;
                foreach (var (body, input) in bodies)
                {
                    var where = $"home={home} body={body}";
                    var reply = IpcJson.Parse("Emptor.SubmitTravel", env.Call("Emptor.SubmitTravel", body));
                    var parses = body.StartsWith("{\"world\":\"", StringComparison.Ordinal) || body.StartsWith("{\"world\":null", StringComparison.Ordinal) || body == "" || body == "null";
                    var t = input?.Trim();
                    var match = string.IsNullOrEmpty(t) ? null
                        : IpcHarness.WorldTable.FirstOrDefault(w => uint.TryParse(t, out var n) ? w.Id == n : string.Equals(w.Name, t, StringComparison.OrdinalIgnoreCase));
                    string? expect = !parses ? "Invalid request JSON: "
                        : string.IsNullOrWhiteSpace(input) ? "Request had no world."
                        : match is null || !match.IsPublic ? $"Unknown world '{input}'."
                        : home == 0 ? "Not logged in."
                        : !RegionRules.GameAllowed(homeRegion).Contains(match.Region) ? $"World '{match.Name}' ("
                        : null;
                    if (expect is not null)
                    {
                        ctx.Equal("rejected", reply.Str("state"), $"{where}: state");
                        ctx.Check(reply.Str("message").StartsWith(expect, StringComparison.Ordinal), $"{where}: message '{reply.Str("message")}', want '{expect}'");
                        ctx.Check(!reply.Has("orderId"), $"{where}: a rejection has no orderId");
                        continue;
                    }
                    accepted++;
                    ctx.Equal("queued", reply.Str("state"), $"{where}: state");
                    ctx.Equal(match!.Name, reply.Str("world"), $"{where}: world");
                    ctx.Equal("lg-1", reply.Str("clientRequestId"), $"{where}: clientRequestId");
                    ctx.Equal(0, reply.Array("items").Count, $"{where}: items (other fields are ignored)");
                    ctx.Check(!reply.Has("failureReason"), $"{where}: failureReason on a queued order");
                    var order = env.Queue.Get(reply.Str("orderId"))!;
                    var r = order.Request;
                    ctx.Check(r.TravelOnly && r.Items.Count == 0 && !r.SkipTravel && r.City is null && !r.V5WorldRule && !r.ReturnToHomeWorld,
                        $"{where}: the queued request is a plain world hop");
                    ctx.Check(MarketBuyRunner.HopsWorld(r) && MarketBuyRunner.UsesGatewayDetour(r), $"{where}: the hop walks to the World Visit aetheryte first");
                    ctx.Equal(reply.Str("orderId"), IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", reply.Str("orderId"))).Str("orderId"), $"{where}: GetOrder");
                    ctx.Equal("true", env.Call("Emptor.CancelOrder", reply.Str("orderId")), $"{where}: CancelOrder");
                    ctx.Equal("cancelled", IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", reply.Str("orderId"))).Str("state"), $"{where}: cancelled");
                }
                // SubmitOrder still wants items.
                ctx.Equal("Request had no items.", IpcJson.Parse("Emptor.SubmitOrder", env.Call("Emptor.SubmitOrder", "{\"world\":\"Jenova\",\"items\":[]}")).Str("message"), $"home={home}: SubmitOrder with no items");
            }
            ctx.Check(accepted > 50, $"only {accepted} accepted cases");
            ctx.Note($"{players.Length * bodies.Count} calls, {accepted} accepted.");
        }, "Every fake world by name, id, case and padding, malformed bodies, x logged out and four home regions.");
    }

    private static IEnumerable<MethodBase> Calls(MethodBase m)
    {
        var il = new IlMethod(m);
        foreach (var ins in il.Instructions)
            if (il.Callee(ins) is { } c)
                yield return c;
    }
}
