using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Ipc;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Issue 47: an IPC reply must not depend on the player's Windows culture.</summary>
internal static class IpcCultureTests
{
    private const string A = "IPC contract";
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>Cultures that change digits' grouping, decimal mark, minus sign, calendar or casing.</summary>
    public static readonly string[] Cultures = { "de-DE", "fr-FR", "ar-SA", "fa-IR", "hi-IN", "tr-TR", "ja-JP", "sv-SE", "fi-FI", "de-CH" };

    /// <summary>
    /// Reply texts known to be formatted in the player's culture today (":N0" in TripPlanner's unplannable reasons).
    /// Each is a regex over the invariant text; a culture diff outside these fails.
    /// </summary>
    private static readonly string[] KnownCultureTexts =
    {
        "^Every listing is above your max of [0-9,]+ gil\\.$",
        "^Only [0-9,]+ of [0-9,]+ listed within your limits on the planned worlds\\.$",
    };

    /// <summary>Methods known to format numbers or dates in the current culture into text that can reach a reply or the trip log.</summary>
    private static readonly HashSet<string> KnownCultureFormatters = new(StringComparer.Ordinal)
    {
        "BoardChooser.Reason", "ReturnPlanner.Plan", "TimingReport.End", "TripPlanner.Plan", "Trip.Note",
        "TripRunner.Step", "TripRunner.PreflightError", "TripRunner.Reconcile", "TripRunner.Summary", "TripRunner.ExplainShort",
    };

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Old calls reply the same in every culture", ctx =>
        {
            var baseline = IpcContractTests.WithCulture(CultureInfo.InvariantCulture, IpcHarness.RunAll);
            foreach (var name in Cultures)
            {
                var got = IpcContractTests.WithCulture(CultureInfo.GetCultureInfo(name), IpcHarness.RunAll);
                ctx.Equal(baseline.Count, got.Count, $"{name}: step count");
                for (var i = 0; i < baseline.Count; i++)
                {
                    var (want, have) = (baseline[i], got[i]);
                    var where = $"{name}: {want.Scenario} {want.Call}({IpcContractTests.Clip(want.Input)})";
                    ctx.Check(IpcHarness.Normalise(want.Reply) == IpcHarness.Normalise(have.Reply),
                        $"{where} replies differently than under the invariant culture: {IpcContractTests.Clip(have.Reply)} vs {IpcContractTests.Clip(want.Reply)}");
                    ctx.Check(want.Parsed == have.Parsed, $"{where}: SubmitOrder reads the request as {have.Parsed}, not {want.Parsed}");
                }
            }
            ctx.Note($"{baseline.Count} v5 calls x {Cultures.Length} cultures");
        }, "Every scenario of the v0.2.14.0 golden replay, rerun under cultures with other digits, separators, calendars and casing, replies byte for byte as under the invariant culture.");

        yield return GeneralTests.T(A, "Trip replies read the same in every culture", ctx =>
        {
            IpcHarness.Install();
            var rng = new Random(4700);
            var known = new HashSet<string>(StringComparer.Ordinal);
            var compared = 0;
            for (var n = 0; n < 150; n++)
            {
                var seed = rng.Next();
                var invariant = IpcContractTests.WithCulture(CultureInfo.InvariantCulture, () => Replies(seed));
                var name = Cultures[n % Cultures.Length];
                var local = IpcContractTests.WithCulture(CultureInfo.GetCultureInfo(name), () => Replies(seed));
                foreach (var (what, want) in invariant)
                {
                    compared++;
                    var have = local[what];
                    foreach (var (path, a, b) in Strings(want, have))
                    {
                        if (KnownCultureTexts.Any(k => Regex.IsMatch(a, k)))
                        {
                            known.Add($"{path}: '{a}' -> '{b}'");
                            continue;
                        }
                        ctx.Check(false, $"seed {seed}, {name}: {what} {path} reads '{b}' but '{a}' under the invariant culture");
                    }
                }
            }
            ctx.Check(compared == 450, $"{compared} replies compared");
            if (known.Count > 0)
                ctx.Warn($"known culture-dependent reply texts ({known.Count} seen), e.g. {string.Join("; ", known.Take(3))}");
        }, "Random plans (planner run in the culture), estimates and trips: PlanTrip, EstimateTrip and GetTrip replies under 10 cultures carry the same JSON as under the invariant culture; the known :N0 planner reasons warn.");

        yield return GeneralTests.T(A, "No new culture-dependent formatting in reply code", ctx =>
        {
            var found = CultureFormatters().GroupBy(f => f.Method).Select(g => (Method: g.Key, What: string.Join(", ", g.Select(x => x.What).Distinct()))).ToList();
            var fresh = found.Where(f => !KnownCultureFormatters.Contains(f.Method)).ToList();
            ctx.Check(fresh.Count == 0, "culture-dependent formatting (no IFormatProvider) in reply-building code: "
                + string.Join("; ", fresh.Select(f => $"{f.Method} formats {f.What}")) + " -- pass CultureInfo.InvariantCulture");
            var stale = KnownCultureFormatters.Where(k => found.All(f => f.Method != k)).ToList();
            ctx.Check(stale.Count == 0, $"KnownCultureFormatters lists methods that no longer format in the current culture: {string.Join(", ", stale)}");
            if (found.Count > 0)
                ctx.Warn($"{found.Count} known culture-dependent formatter(s): {string.Join("; ", found.Select(f => $"{f.Method} ({f.What})"))}");
        }, "IL scan of the code that builds IPC replies (EmptorIpc and what it reaches, the planner, the estimator): interpolations and Format/ToString calls that format a number, date or time without a provider.");
    }

    /// <summary>
    /// The reply parts built from one seed, in the current culture. ToPlanDto/ToEstimateReply need the bags and item
    /// sheet (bag slots), so the plan's texts are taken as those two forward them: unplannable[].reason and warnings verbatim.
    /// </summary>
    private static Dictionary<string, string> Replies(int seed)
    {
        var rng = new Random(seed);
        var plan = RandomPlan(rng);
        var estimate = IpcTrips.RandomEstimate(rng);
        var trip = IpcTrips.RandomTrip(rng, (TripState)rng.Next(Enum.GetValues<TripState>().Length), (TripEndLocation)rng.Next(Enum.GetValues<TripEndLocation>().Length));
        trip.Plan = plan;
        var texts = new { unplannable = plan.Unplannable.Select(u => new { itemId = u.ItemId, missingQuantity = u.MissingQuantity, reason = u.Reason }).ToList(), warnings = plan.Warnings };
        return new Dictionary<string, string>
        {
            ["PlanTrip/EstimateTrip planner texts"] = JsonSerializer.Serialize(texts, IpcTrips.JsonOpts),
            ["EstimateTrip estimate"] = IpcTrips.EstimateReply(estimate),
            ["GetTrip"] = IpcTrips.TripReply(trip, rng.Next(2) == 0 ? null : rng.Next(99999), null),
        };
    }

    private static readonly DateTimeOffset Now = new(2025, 6, 1, 18, 0, 0, TimeSpan.Zero);

    /// <summary>The real planner on random listings, with ceilings and shortages so every reason and warning comes up.</summary>
    private static TripPlan RandomPlan(Random rng)
    {
        var worlds = Worlds.AllPublic().Select(Worlds.ToPlanWorld).ToDictionary(w => w.Id);
        var ids = worlds.Keys.ToList();
        var items = new List<PlanItem>();
        var listings = new List<MarketListing>();
        foreach (var it in IpcHarness.ItemTable.Where(i => i.Marketable).OrderBy(_ => rng.Next()).Take(rng.Next(1, 5)))
        {
            var basePrice = rng.NextInt64(500, 2_000_000);
            items.Add(new PlanItem
            {
                ItemId = it.Id, Name = it.Name, Quantity = rng.Next(1, 3) == 1 ? rng.Next(1, 20) : rng.Next(1000, 9999),
                Quality = (PlanQuality)rng.Next(3), MaxUnitPrice = rng.Next(3) == 0 ? 0 : basePrice * rng.Next(50, 200) / 100,
                Overshoot = (PlanOvershoot)rng.Next(3), OvershootLimitPercent = rng.Next(0, 100),
            });
            for (var k = rng.Next(0, 25); k > 0; k--)
                listings.Add(new MarketListing(it.Id, ids[rng.Next(ids.Count)], basePrice * rng.Next(80, 400) / 100, rng.Next(1, 999), rng.Next(2) == 0,
                    Now.AddHours(-rng.NextDouble() * 100).ToUnixTimeMilliseconds()));
        }
        var start = worlds[ids[rng.Next(ids.Count)]];
        var options = PlannerOptions.ForPreset((TripPreset)rng.Next(4));
        options.Now = Now;
        options.MaxTripMinutes = rng.Next(3) == 0 ? rng.Next(5, 60) : 0;
        return TripPlanner.Plan(items, listings, worlds, start, options);
    }

    /// <summary>Every string leaf that differs between two replies of the same shape (other differences fail as a whole).</summary>
    private static IEnumerable<(string Path, string Want, string Have)> Strings(string want, string have)
    {
        var a = IpcHarness.Normalise(want);
        var b = IpcHarness.Normalise(have);
        if (a == b)
            yield break;
        var la = Leaves(JsonDocument.Parse(a).RootElement, "$").ToList();
        var lb = Leaves(JsonDocument.Parse(b).RootElement, "$").ToList();
        if (la.Count != lb.Count || la.Zip(lb).Any(p => p.First.Path != p.Second.Path || p.First.Kind != p.Second.Kind || p.First.Kind != JsonValueKind.String && p.First.Text != p.Second.Text))
        {
            yield return ("(shape)", a, b);
            yield break;
        }
        foreach (var (x, y) in la.Zip(lb))
            if (x.Text != y.Text)
                yield return (x.Path, x.Text, y.Text);
    }

    private static IEnumerable<(string Path, JsonValueKind Kind, string Text)> Leaves(JsonElement e, string path)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                    foreach (var l in Leaves(p.Value, path + "." + p.Name))
                        yield return l;
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var x in e.EnumerateArray())
                    foreach (var l in Leaves(x, $"{path}[{i++}]"))
                        yield return l;
                break;
            case JsonValueKind.String:
                yield return (path, e.ValueKind, e.GetString()!);
                break;
            default:
                yield return (path, e.ValueKind, e.GetRawText());
                break;
        }
    }

    private static readonly Type[] Culture =
    {
        typeof(double), typeof(float), typeof(decimal), typeof(int), typeof(long), typeof(uint), typeof(ulong), typeof(short),
        typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan),
    };

    /// <summary>The types whose methods build reply text: EmptorIpc (and its nested types), the planner, estimator, board and return choosers, and the trip runner whose messages GetTrip returns.</summary>
    private static bool ReplyCode(Type? t)
    {
        for (; t?.DeclaringType is not null; t = t.DeclaringType) { }
        return t is not null && (t == typeof(EmptorIpc) || t.Namespace == "Emptor.Planning" || t == typeof(TripPlanningService) || t == typeof(TripRunner) || t == typeof(Trip));
    }

    /// <summary>
    /// Methods that format a number or date in the current culture: an interpolation without a provider holding a
    /// formatted number/date, string.Format without a provider whose format has a ':' specifier, or ToString(format) on one.
    /// </summary>
    public static IEnumerable<(string Method, string What)> CultureFormatters()
    {
        foreach (var m in IlMethod.AllMethods(typeof(EmptorIpc).Assembly).Where(m => ReplyCode(m.DeclaringType)))
        {
            var il = new IlMethod(m);
            var calls = il.Instructions.Select(i => (Ins: i, Callee: il.Callee(i))).Where(c => c.Callee is not null).ToList();
            var noProvider = calls.Any(c => c.Callee is ConstructorInfo { DeclaringType: var d } ctor && d == typeof(DefaultInterpolatedStringHandler)
                && ctor.GetParameters().Length == 2);
            var whats = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (ins, callee) in calls)
            {
                if (noProvider && callee is MethodInfo { Name: "AppendFormatted", IsGenericMethod: true } af && af.DeclaringType == typeof(DefaultInterpolatedStringHandler))
                {
                    var t = af.GetGenericArguments()[0];
                    var withFormat = af.GetParameters().Any(p => p.Name == "format");
                    // A plain integer only differs by the minus sign; floating point, dates and any explicit format differ outright.
                    if (Culture.Contains(t) && (withFormat || t == typeof(double) || t == typeof(float) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset)))
                        whats.Add($"{{{t.Name}{(withFormat ? ":fmt" : string.Empty)}}}");
                }
                if (callee is MethodInfo { Name: "Format" } f && f.DeclaringType == typeof(string) && f.GetParameters()[0].ParameterType == typeof(string))
                {
                    var fmt = il.Instructions.Take(il.Instructions.IndexOf(ins)).Select(il.String).LastOrDefault(s => s is not null);
                    if (fmt is not null && Regex.IsMatch(fmt, "\\{\\d+:"))
                        whats.Add($"string.Format(\"{fmt}\")");
                }
                if (callee is MethodInfo { Name: "ToString" } ts && Culture.Contains(ts.DeclaringType) && ts.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(string))
                    whats.Add($"{ts.DeclaringType!.Name}.ToString(fmt)");
            }
            if (whats.Count > 0)
                yield return ($"{Outer(m.DeclaringType!).Name}.{Regex.Replace(m.Name, "^<([^>]+)>.*$", "$1")}", string.Join(", ", whats));
        }
    }

    private static Type Outer(Type t)
    {
        while (t.DeclaringType is not null && t.Name.StartsWith('<'))
            t = t.DeclaringType;
        return t;
    }
}
