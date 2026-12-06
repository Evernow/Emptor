using System.Reflection;
using System.Reflection.Emit;
using Emptor.Buying;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Purchase bookkeeping: overshoot, unique caps, learned timings, region reach, listing pickers, pauses.</summary>
internal static class PlannerBookkeepingTests
{
    private const string A = "PlannerGeneral";

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Overshoot limit holds over every stack, need and percent", OvershootExhaustive,
            "Every (stack, remaining, quantity, %): a stack is allowed iff the total after it stays within quantity + ceil(quantity x % / 100); planner and buyer agree.");
        yield return GeneralTests.T(A, "Purchase sequences never exceed wanted + allowance", OvershootSequences,
            "Random listings bought the buyer's way: totals stay within the policy, and no fitting stack is left while short.");
        yield return GeneralTests.T(A, "Unique items never exceed the unique cap", UniqueCaps,
            "Every (wanted, held) and random repeated lines: at most one held in total; the buyer never buys past the cap.");
        yield return GeneralTests.T(A, "Learned timing samples stay plausible", TimingSamples,
            "Random sample sequences and saved stores: only 0-cap samples are kept, at most Keep per step, loaded data is pruned.");
        yield return GeneralTests.T(A, "Step timers reset at every order and item boundary", StepTimerResets,
            "IL: every MarketBuyRunner method that starts/ends an order or moves to the next item resets the step timers.");
        yield return GeneralTests.T(A, "Region reach matrix for v5 calls and trips", RegionMatrix,
            "Every home x target region x travel-region choice: v5 = home + Oceania; trips = home + allowed picks under the 1 Dec 2026 rules.");
        yield return GeneralTests.T(A, "Test listing pickers prefer listings reviewed in the last 6 h, then 24 h", PickersPreferFresh,
            "AgeBucket matches the 6 h / 24 h rule on random ages; IL: every self-test method that orders MarketListings ranks by AgeBucket.");
        yield return GeneralTests.T(A, "No between-purchase pause when nothing is left to buy", NoPauseWhenDone,
            "Random buyer states: MoreToBuy only when short and a stack fits; IL: every between-purchase/item pause is behind such a check.");
        yield return GeneralTests.T(A, "A UI city preference never pins a trip board", PreferredCityNotATripConstraint,
            "IL: no method that reads Settings' PreferredCity builds a trip request, a cheapest-board choice or runs trip code.");
    }

    // ---- 30/7/8: overshoot ---------------------------------------------------------------

    /// <summary>Limit % of the line's quantity, rounded up, in whole units.</summary>
    private static int Allowance(int quantity, int pct) => (quantity * pct + 99) / 100;

    private static void OvershootExhaustive(TestContext ctx)
    {
        long cases = 0, wrong = 0, disagree = 0;
        var examples = new List<string>();
        for (var q = 1; q <= 80; q++)
            for (var pct = 0; pct <= 100; pct++)
            {
                var plan = new PlanItem { Quantity = q, Overshoot = PlanOvershoot.Limit, OvershootLimitPercent = pct };
                var skip = new PlanItem { Quantity = q, Overshoot = PlanOvershoot.Skip, OvershootLimitPercent = pct };
                var cap = q + Allowance(q, pct);
                for (var remaining = 0; remaining <= q; remaining++)
                {
                    var bought = q - remaining;
                    for (var stack = 1; stack <= 2 * q + 2; stack++)
                    {
                        cases++;
                        var expected = bought + stack <= cap;
                        var actual = OvershootRules.LimitAllows(stack, remaining, q, pct);
                        if (actual != expected)
                        {
                            wrong++;
                            if (examples.Count < 6)
                                examples.Add($"q={q} {pct}% bought={bought} stack={stack}: {(actual ? "allowed" : "refused")}, total {bought + stack} vs cap {cap}");
                        }
                        if (TripPlanner.OvershootAllows(plan, stack, remaining) != actual
                            || TripPlanner.OvershootAllows(skip, stack, remaining) != stack <= remaining)
                            disagree++;
                    }
                }
            }
        ctx.Note($"{cases:N0} cases");
        ctx.Check(wrong == 0, $"{wrong:N0} of {cases:N0} cases break the limit rule, e.g. " + string.Join("; ", examples));
        ctx.Check(disagree == 0, $"planner and buyer disagree on {disagree:N0} cases");
    }

    internal static List<CandidateListing> RandomBoard(Random r, uint itemId, int max)
    {
        var list = new List<CandidateListing>();
        for (var k = r.Next(0, max); k > 0; k--)
            list.Add(new CandidateListing((ulong)(list.Count + 1), 7, r.Next(10, 500), 0, r.Next(5) == 0 ? 99 : r.Next(1, 40), r.Next(2) == 0, itemId));
        return list;
    }

    private static void OvershootSequences(TestContext ctx)
    {
        var r = new Random(3078);
        for (var n = 0; n < 20000; n++)
        {
            var item = new BuyRequestItem
            {
                ItemId = 1, Quantity = r.Next(1, 61), Overshoot = (OvershootPolicy)r.Next(3), OvershootLimitPercent = r.Next(0, 101),
                MaxUnitPrice = 10_000,
            };
            var board = RandomBoard(r, 1, 13);
            var ids = new HashSet<ulong>();
            int bought = 0, last = 0;
            var where = $"case {n}: {item.Overshoot} {item.OvershootLimitPercent}% of {item.Quantity}, board "
                + string.Join(",", board.Select(l => $"{l.UnitPrice}x{l.Quantity}"));
            while (bought < item.Quantity && MarketBuyRunner.PickFrom(board, ids, item, bought) is { } pick)
            {
                ids.Add(pick.ListingId);
                bought += pick.Quantity;
                last = pick.Quantity;
            }
            var limit = item.Overshoot switch
            {
                OvershootPolicy.Skip => item.Quantity,
                OvershootPolicy.Limit => item.Quantity + Allowance(item.Quantity, item.OvershootLimitPercent),
                _ => item.Quantity - 1 + last,
            };
            if (bought > Math.Max(limit, item.Quantity))
                ctx.Check(false, $"{where}: bought {bought}, more than {limit}");
            if (bought < item.Quantity)
            {
                var left = item.Quantity - bought;
                foreach (var l in board.Where(l => !ids.Contains(l.ListingId)))
                {
                    var fits = item.Overshoot switch
                    {
                        OvershootPolicy.Skip => l.Quantity <= left,
                        OvershootPolicy.Limit => bought + l.Quantity <= limit,
                        _ => true,
                    };
                    if (fits)
                        ctx.Check(false, $"{where}: stopped at {bought} though the {l.Quantity} stack fits");
                }
            }
            // The planner fills the same board the same way.
            if (board.Count > 0 && item.Overshoot != OvershootPolicy.Allow)
            {
                var w = new PlanWorld(1, "W1", "DC", "North-America");
                var plan = TripPlanner.Plan(
                    new[] { new PlanItem { ItemId = 1, Quantity = item.Quantity, Overshoot = TripPlanningService.ToPlan(item.Overshoot), OvershootLimitPercent = item.OvershootLimitPercent } },
                    board.Select(l => new MarketListing(1, 1, l.UnitPrice, l.Quantity, l.Hq, PlannerPropertyTests.Now.ToUnixTimeMilliseconds())),
                    new Dictionary<uint, PlanWorld> { [1] = w }, w, new PlannerOptions { Now = PlannerPropertyTests.Now, MaxStops = 0 });
                var planned = plan.Legs.SelectMany(l => l.Items).Sum(i => i.ExpectedUnits);
                if (planned > limit)
                    ctx.Check(false, $"{where}: planner plans {planned} units, more than {limit}");
            }
        }
    }

    // ---- 31a: unique ----------------------------------------------------------------------

    private static void UniqueCaps(TestContext ctx)
    {
        for (var wanted = -2; wanted <= 60; wanted++)
            for (var held = 0; held <= 4; held++)
            {
                var cap = UniqueRules.Cap(wanted, held);
                var room = held >= 1 ? 0 : 1;
                var expected = wanted <= 0 ? wanted : Math.Min(wanted, room);
                ctx.Check(cap == expected, $"Cap({wanted}, held {held}) = {cap}, rule says {expected}");
                ctx.Check((UniqueRules.Note("X", wanted, held) is null) == (cap == wanted), $"Note({wanted}, held {held}) disagrees with the cap {cap}");
            }

        var r = new Random(311);
        for (var n = 0; n < 5000; n++)
        {
            var held = r.Next(3) == 0 ? 1 : 0;
            var lines = Enumerable.Range(0, r.Next(1, 6)).Select(_ => r.Next(0, 5)).ToList();
            // Lines of one unique item, each capped against what is held plus what earlier lines took.
            var taken = 0;
            foreach (var w in lines)
            {
                var cap = UniqueRules.Cap(w, held + taken);
                taken += Math.Max(0, cap);
            }
            if (held + taken > 1 && taken > 0)
                ctx.Check(false, $"case {n}: lines {string.Join(",", lines)} with {held} held take {taken}");

            // The buyer with that cap never buys past it, whatever the policy.
            var item = new BuyRequestItem { ItemId = 1, Quantity = Math.Max(0, UniqueRules.Cap(Math.Max(1, lines[0]), held)), Overshoot = (OvershootPolicy)r.Next(3) };
            var board = Enumerable.Range(1, r.Next(0, 6)).Select(i => new CandidateListing((ulong)i, 1, r.Next(10, 99), 0, 1, false, 1)).ToList();
            var ids = new HashSet<ulong>();
            var bought = 0;
            while (bought < item.Quantity && MarketBuyRunner.PickFrom(board, ids, item, bought) is { } pick)
            {
                ids.Add(pick.ListingId);
                bought += pick.Quantity;
            }
            if (held + bought > 1)
                ctx.Check(false, $"case {n}: bought {bought} of a unique item with {held} held");
        }
    }

    // ---- 37/16: learned timings --------------------------------------------------------------

    private static double RandomSample(Random r) => r.Next(10) switch
    {
        0 => -r.NextDouble() * 10,
        1 => 0,
        2 => double.NaN,
        3 => TimingLearner.MaxSampleSeconds + r.NextDouble() * 1000,
        4 => TimingLearner.MaxSampleSeconds,
        _ => r.NextDouble() * TimingLearner.MaxSampleSeconds,
    };

    private static void TimingSamples(TestContext ctx)
    {
        var r = new Random(3716);
        var steps = new[] { TimingLearner.WorldHop, TimingLearner.PerItemSearch, TimingLearner.PerPurchase, TimingLearner.BetweenLegs };
        for (var n = 0; n < 2000; n++)
        {
            var store = new Dictionary<string, List<double>>();
            var kept = steps.ToDictionary(s => s, _ => new List<double>());
            for (var k = r.Next(0, 150); k > 0; k--)
            {
                var step = steps[r.Next(steps.Length)];
                var s = RandomSample(r);
                TimingLearner.Add(store, step, s);
                // What is stored is the rounded value, so that is what must be valid.
                var stored = Math.Round(s, 2);
                if (stored > 0 && stored <= TimingLearner.MaxSampleSeconds)
                    kept[step].Add(stored);
            }
            foreach (var (step, list) in store)
            {
                if (list.Count > TimingLearner.Keep || list.Any(s => !TimingLearner.Valid(s)))
                    ctx.Check(false, $"case {n}: {step} holds {list.Count} samples, invalid: {string.Join(",", list.Where(s => !TimingLearner.Valid(s)))}");
                if (!list.SequenceEqual(kept[step].TakeLast(TimingLearner.Keep)))
                    ctx.Check(false, $"case {n}: {step} keeps the wrong samples");
            }

            // A store saved by an older build (any cap) is pruned on load.
            var cfg = new Configuration { LearnedSeconds = new() };
            var dirty = 0;
            foreach (var step in steps.Where(_ => r.Next(2) == 0))
            {
                var list = Enumerable.Range(0, r.Next(0, 60)).Select(_ => RandomSample(r)).ToList();
                dirty += list.Count(s => !TimingLearner.Valid(s));
                cfg.LearnedSeconds[step] = list;
            }
            var changed = cfg.Normalize();
            var leftBad = cfg.LearnedSeconds.Values.SelectMany(v => v).Count(s => !TimingLearner.Valid(s));
            if (leftBad > 0 || cfg.LearnedSeconds.Values.Any(v => v.Count == 0) || (dirty > 0) != changed.Any(c => c.Contains("learned", StringComparison.Ordinal)))
                ctx.Check(false, $"case {n}: after loading, {leftBad} invalid samples remain ({dirty} were saved); changes: {string.Join("; ", changed)}");
        }

        // The plugin prunes on load.
        var ctor = typeof(Plugin).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        ctx.Check(ctor.Select(c => new IlMethod(c)).Any(il => il.Instructions.Any(i => il.Callee(i) is { Name: nameof(Configuration.Normalize) } m && m.DeclaringType == typeof(Configuration))),
            "Plugin's constructor never calls Configuration.Normalize, so saved timings aren't pruned on load");
    }

    private static int? ConstInt(IlInstruction ins)
    {
        if (ins.Op == OpCodes.Ldc_I4_S || ins.Op == OpCodes.Ldc_I4) return (int)ins.Operand;
        if (ins.Op == OpCodes.Ldc_I4_M1) return -1;
        var ops = new[] { OpCodes.Ldc_I4_0, OpCodes.Ldc_I4_1, OpCodes.Ldc_I4_2, OpCodes.Ldc_I4_3, OpCodes.Ldc_I4_4, OpCodes.Ldc_I4_5, OpCodes.Ldc_I4_6, OpCodes.Ldc_I4_7, OpCodes.Ldc_I4_8 };
        var i = Array.IndexOf(ops, ins.Op);
        return i >= 0 ? i : null;
    }

    private static void StepTimerResets(TestContext ctx)
    {
        var t = typeof(MarketBuyRunner);
        var phase = t.GetNestedType("Phase", BindingFlags.NonPublic)!;
        var itemNext = (int)Enum.Parse(phase, "ItemNext");
        var orderField = t.GetField("order", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var checkedMethods = 0;
        foreach (var m in IlMethod.AllMethods(t.Assembly).Where(m => m.DeclaringType == t))
        {
            var il = new IlMethod(m);
            var ins = il.Instructions;
            var why = new List<string>();
            for (var i = 0; i < ins.Count; i++)
            {
                if (ins[i].Op == OpCodes.Stfld && il.Field(ins[i]) == orderField)
                    why.Add("sets the order");
                if (il.Callee(ins[i]) is { Name: "Goto" or "ThinkThen" } c && c.DeclaringType == t
                    && ins.Skip(Math.Max(0, i - 3)).Take(Math.Min(i, 3)).Any(x => ConstInt(x) == itemNext))
                    why.Add("moves to the next item");
            }
            if (why.Count == 0)
                continue;
            checkedMethods++;
            var resets = ins.Any(x => il.Callee(x) is { Name: "ResetStepTimers" } rc && rc.DeclaringType == t);
            ctx.Check(resets, $"MarketBuyRunner.{m.Name} {string.Join(" and ", why.Distinct())} without resetting the step timers: a search or purchase timing would span it");
        }
        ctx.Check(checkedMethods >= 3, $"only {checkedMethods} boundary methods found; the IL scan no longer sees the runner's order/item boundaries");
    }

    // ---- 40: regions ------------------------------------------------------------------------

    private static void RegionMatrix(TestContext ctx)
    {
        uint jp = RegionRules.Japan, na = RegionRules.NorthAmerica, eu = RegionRules.Europe, oc = RegionRules.Oceania;
        var all = new[] { jp, na, eu, oc };
        // Game rules since 1 Dec 2026: everyone may visit Oceania; NA and EU each other; Japan only Oceania; Oceania stays.
        bool GameRule(uint home, uint target) => target == home || target == oc && home != 0
            || (home == na && target == eu) || (home == eu && target == na);
        bool V5Rule(uint home, uint target) => target == home || target == oc && home != 0;

        foreach (var home in all.Append(0u))
            foreach (var target in all)
            {
                ctx.Check(RegionRules.GameAllowed(home).Contains(target) == GameRule(home, target),
                    $"trips: home {RegionRules.NameOf(home)} -> {RegionRules.NameOf(target)} should be {(GameRule(home, target) ? "allowed" : "refused")}");
                ctx.Check(RegionRules.V5Allowed(home).Contains(target) == V5Rule(home, target) || home == 0,
                    $"v5: home {RegionRules.NameOf(home)} -> {RegionRules.NameOf(target)} should be {(V5Rule(home, target) ? "allowed" : "refused")}");
                if (home != 0)
                {
                    ctx.Check(RegionRules.GameAllowed(home)[0] == home, $"trips: {RegionRules.NameOf(home)} isn't listed first");
                    ctx.Check(RegionRules.V5Allowed(home)[0] == home, $"v5: {RegionRules.NameOf(home)} isn't listed first");
                }
            }

        // Every subset of picks, spelled every way the settings and IPC accept, plus junk.
        var spellings = new Dictionary<uint, string[]>
        {
            [jp] = new[] { "Japan", "jp" }, [na] = new[] { "North-America", "na", "north america" },
            [eu] = new[] { "Europe", "EU" }, [oc] = new[] { "Oceania", "materia", "oce" },
        };
        var r = new Random(40);
        foreach (var home in all)
            for (var mask = 0; mask < 16; mask++)
                for (var spell = 0; spell < 4; spell++)
                {
                    var picks = all.Where((_, i) => (mask & (1 << i)) != 0).ToList();
                    var names = picks.Select(p => spellings[p][r.Next(spellings[p].Length)]).ToList();
                    if (spell == 3) names.Add("Atlantis");
                    var got = RegionRules.TravelRegions(home, names);
                    var expected = all.Where(t => t == home || picks.Contains(t) && GameRule(home, t)).ToHashSet();
                    ctx.Check(got.Count > 0 && got[0] == home && got.ToHashSet().SetEquals(expected) && got.Distinct().Count() == got.Count,
                        $"home {RegionRules.NameOf(home)} picks [{string.Join(",", names)}]: got [{string.Join(",", got.Select(RegionRules.NameOf))}], "
                        + $"expected [{string.Join(",", expected.Select(RegionRules.NameOf))}]");
                }
        foreach (var id in all)
            ctx.Check(RegionRules.IdOf(RegionRules.NameOf(id)) == id, $"region {id} name round trip");
    }

    // ---- 52: test pickers ----------------------------------------------------------------------

    private static void PickersPreferFresh(TestContext ctx)
    {
        var bucket = typeof(GameSelfTests).GetMethod("AgeBucket", BindingFlags.NonPublic | BindingFlags.Static);
        ctx.Check(bucket is not null, "GameSelfTests.AgeBucket is gone");
        var r = new Random(52);
        for (var n = 0; n < 5000; n++)
        {
            var hours = r.NextDouble() * 80;
            if (Math.Abs(hours - 6) < 0.05 || Math.Abs(hours - 24) < 0.05)
                continue;
            var l = new MarketListing(1, 1, 100, 1, false, DateTimeOffset.UtcNow.AddHours(-hours).ToUnixTimeMilliseconds());
            var got = (int)bucket!.Invoke(null, new object[] { l })!;
            if (got != PlannerPropertyTests.Bucket(hours))
                ctx.Check(false, $"a listing reviewed {hours:0.00} h ago is in bucket {got}, the rule says {PlannerPropertyTests.Bucket(hours)}");
        }

        // Every self-test that ranks listings to pick one ranks by freshness.
        var pickers = 0;
        var stale = new List<string>();
        foreach (var m in IlMethod.AllMethods(typeof(GameSelfTests).Assembly).Where(m => m.DeclaringType?.Namespace == "Emptor.Testing"))
        {
            var il = new IlMethod(m);
            var orders = il.Instructions.Any(i => il.Callee(i) is MethodInfo { IsGenericMethod: true } c
                && c.DeclaringType == typeof(Enumerable) && c.Name is "OrderBy" or "OrderByDescending"
                && c.GetGenericArguments()[0] == typeof(MarketListing));
            if (!orders)
                continue;
            pickers++;
            if (!UsesBucket(m, 0))
                stale.Add($"{m.DeclaringType!.FullName}::{m.Name}");
        }
        ctx.Check(stale.Count == 0, $"ranks MarketListings without AgeBucket, so it may pick a stale listing: {string.Join(", ", stale)}");
        ctx.Check(pickers > 0, "no self-test listing picker found");
        ctx.Note($"{pickers} listing pickers checked");
    }

    /// <summary>Calls AgeBucket itself or in a lambda it passes on.</summary>
    private static bool UsesBucket(MethodBase m, int depth)
    {
        foreach (var i in new IlMethod(m).Instructions.Where(i => i.Op == OpCodes.Ldftn || i.Op == OpCodes.Call))
        {
            var target = Resolve(m, i);
            if (target?.Name == "AgeBucket")
                return true;
            if (i.Op == OpCodes.Ldftn && depth < 2 && target is not null && target.GetMethodBody() is not null && UsesBucket(target, depth + 1))
                return true;
        }
        return false;
    }

    private static MethodBase? Resolve(MethodBase m, IlInstruction i)
    {
        try
        {
            return m.Module.ResolveMethod((int)i.Operand,
                m.DeclaringType?.IsGenericType == true ? m.DeclaringType.GetGenericArguments() : null,
                m.IsGenericMethod ? m.GetGenericArguments() : null);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ---- 6: no dead pause ------------------------------------------------------------------------

    private static void NoPauseWhenDone(TestContext ctx)
    {
        var r = new Random(606);
        for (var n = 0; n < 20000; n++)
        {
            var item = new BuyRequestItem { ItemId = 1, Quantity = r.Next(0, 40), Overshoot = (OvershootPolicy)r.Next(3), OvershootLimitPercent = r.Next(0, 101) };
            var board = RandomBoard(r, 1, 10);
            var ids = board.Where(_ => r.Next(3) == 0).Select(l => l.ListingId).ToHashSet();
            var bought = r.Next(0, 60);
            var more = MarketBuyRunner.MoreToBuy(board, ids, item, bought);
            var next = MarketBuyRunner.PickFrom(board, ids, item, bought);
            var expected = bought < item.Quantity && next is not null;
            if (more != expected)
                ctx.Check(false, $"case {n}: bought {bought}/{item.Quantity}, next {(next is null ? "none" : next.Value.Quantity.ToString())}: MoreToBuy says {more}");
            if (next is { } pick && ids.Contains(pick.ListingId))
                ctx.Check(false, $"case {n}: picked listing {pick.ListingId} that was already bought");
        }

        // Every long pause between purchases or items is decided by a check that work is left.
        var t = typeof(MarketBuyRunner);
        var pauses = new[] { nameof(HumanTiming.BetweenPurchases), nameof(HumanTiming.BetweenItems) };
        var found = 0;
        foreach (var m in IlMethod.AllMethods(t.Assembly).Where(m => m.DeclaringType == t))
        {
            var il = new IlMethod(m);
            var ins = il.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                if (il.Callee(ins[i]) is not { } c || c.DeclaringType != typeof(HumanTiming) || !pauses.Contains(c.Name))
                    continue;
                found++;
                // The last work check before the pause must be followed by a branch on it, with no other step in between.
                var check = Enumerable.Range(0, i).LastOrDefault(k => il.Callee(ins[k]) is { Name: nameof(MarketBuyRunner.MoreToBuy) or "CancelledNow" } w
                    && w.DeclaringType == t, -1);
                var guarded = check >= 0
                    && Enumerable.Range(check + 1, i - check - 1).Any(j => ins[j].Op.FlowControl == FlowControl.Cond_Branch)
                    && !Enumerable.Range(check + 1, i - check - 1).Any(j => il.Callee(ins[j]) is { Name: "Goto" or "ThinkThen" or "StopItem" } s && s.DeclaringType == t);
                ctx.Check(guarded, $"MarketBuyRunner.{m.Name} schedules {c.Name} without first checking that anything is left to buy");
            }
        }
        ctx.Check(found >= 2, $"only {found} pause call sites found");
    }

    // ---- 23: PreferredCity ------------------------------------------------------------------------

    private static void PreferredCityNotATripConstraint(TestContext ctx)
    {
        var asm = typeof(Configuration).Assembly;
        var getter = typeof(Configuration).GetProperty(nameof(Configuration.PreferredCity))!.GetMethod!;
        var tripTypes = new[] { typeof(TripRunner), typeof(TripPlanningService), typeof(BoardChooser), typeof(Emptor.GameData.BoardPicker), typeof(StartAnchors) };
        var forbidden = new MethodBase?[]
        {
            typeof(TripRequest).GetProperty(nameof(TripRequest.City))!.SetMethod,
            typeof(BuyRequest).GetProperty(nameof(BuyRequest.CheapestBoard))?.SetMethod,
            typeof(BuyRequest).GetProperty(nameof(BuyRequest.MoreHopsAfter))?.SetMethod,
        }.Where(x => x is not null).ToList();
        var readers = 0;
        foreach (var m in IlMethod.AllMethods(asm))
        {
            var il = new IlMethod(m);
            if (!il.Instructions.Any(i => il.Callee(i) == getter))
                continue;
            readers++;
            var owner = m.DeclaringType;
            while (owner?.DeclaringType is not null && owner.Name.StartsWith('<'))
                owner = owner.DeclaringType;
            ctx.Check(!tripTypes.Contains(owner), $"{IlMethod.Owner(m)} reads PreferredCity inside trip code");
            foreach (var i in il.Instructions)
            {
                var c = il.Callee(i);
                if (c is not null && (forbidden.Contains(c) || tripTypes.Contains(c.DeclaringType)
                    || c is ConstructorInfo && c.DeclaringType == typeof(TripRequest)))
                    ctx.Check(false, $"{IlMethod.Owner(m)} reads PreferredCity and uses {c.DeclaringType?.Name}.{c.Name}: the UI preference would pin trip boards");
            }
        }
        ctx.Note($"{readers} PreferredCity readers checked");
    }
}
