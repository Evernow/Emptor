using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Emptor.Buying;
using Emptor.Ipc;
using Emptor.Logging;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>
/// The v5 IPC contract (v0.2.14.0, e6b2e88): every old call's replies, gate registrations and public enums,
/// diffed against goldens generated from that release's own code.
/// </summary>
internal static class IpcContractTests
{
    private const string A = "IPC contract";
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>An agreed difference from v0.2.14.0: which call, what differs, why it is allowed.</summary>
    private sealed record Allowed(string Call, string What, string Reason, Func<IpcHarness.Step, IpcHarness.Step, bool> Applies);

    /// <summary>
    /// The only differences from v0.2.14.0 the v5 calls may show. Entries marked "runtime" describe outcomes of
    /// in-game buying that no offline reply can show; they stay listed so the contract is written down in one place.
    /// </summary>
    private static readonly Allowed[] AllowList =
    {
        new("Emptor.ApiVersion", "returns the current API version instead of 5",
            "API v6 adds the trip calls; the v5 calls keep their shapes (README 'Coming from v5').",
            (old, now) => old.Reply == "5" && now.Reply == EmptorApi.Current.ToString(CultureInfo.InvariantCulture)),
        new("Emptor.IsBusy", "runtime: also true while a shopping trip runs",
            "A trip drives the same runner; callers must not start an order mid-trip.", (_, _) => false),
        new("Emptor.OrderCompleted", "runtime: also fires for the orders a trip's legs submit",
            "Trip legs are ordinary orders on the same queue.", (_, _) => false),
        new("Emptor.GetOrder", "runtime: outcomes include the buying fixes (board walker, Limit overshoot, unique items as UniqueHeld, "
            + "the can't-equip tick, closing a purchase dialog Emptor can't answer)",
            "Agreed fixes to how orders are bought; reply shapes and texts are unchanged. UniqueHeld is appended to StopReason.",
            (_, _) => false),
    };

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Old calls reply exactly as v0.2.14.0", ctx =>
        {
            var steps = GoldenSteps();
            var now = WithCulture(CultureInfo.InvariantCulture, IpcHarness.RunAll);
            ctx.Equal(steps.Count, now.Count, "scenario steps (the fixture and IpcHarness.RunAll must list the same cases; regenerate the fixture if the harness changed)");
            var used = new HashSet<Allowed>();
            var failures = new List<string>();
            for (var i = 0; i < steps.Count; i++)
            {
                var (old, cur) = (steps[i], now[i]);
                ctx.Check(old.Scenario == cur.Scenario && old.Call == cur.Call && old.Input == cur.Input,
                    $"step {i}: the fixture has {old.Call}({old.Input}) in '{old.Scenario}', the harness {cur.Call}({cur.Input}) in '{cur.Scenario}'; regenerate the fixture");
                var diffs = JsonDiff.Compare(old.Reply, cur.Reply);
                var parsedDiffs = old.Parsed == cur.Parsed ? new List<string>() : JsonDiff.Compare(old.Parsed ?? "null", cur.Parsed ?? "null").Select(d => "parsed request " + d).ToList();
                if (diffs.Count + parsedDiffs.Count == 0)
                    continue;
                var allow = AllowList.FirstOrDefault(a => a.Call == old.Call && a.Applies(old, cur));
                if (allow is not null)
                {
                    used.Add(allow);
                    continue;
                }
                failures.Add($"{old.Call}({Clip(old.Input)}) [{old.Scenario}]: {string.Join("; ", diffs.Concat(parsedDiffs).Take(4))}");
            }
            foreach (var a in used)
                ctx.Note($"allowed: {a.Call} {a.What} ({a.Reason})");
            ctx.Check(failures.Count == 0, $"{failures.Count} v5 replies differ from v0.2.14.0, first: {string.Join(" | ", failures.Take(3))}");
        }, "Replays every v5 call over a broad input set (incl. LootGoblin's request) and diffs reply keys, JSON types and texts against goldens from e6b2e88.");

        yield return GeneralTests.T(A, "Every v0.2.14.0 gate is still registered with its signature", ctx =>
        {
            var fixture = Golden();
            var golden = Enumerable.Range(0, fixture.Array("gates").Count)
                .ToDictionary(i => fixture.Str($"gates[{i}].name"), i => fixture.Str($"gates[{i}].signature"));
            var env = IpcHarness.NewEnv();
            foreach (var (name, signature) in golden)
            {
                ctx.Check(env.Gates.TryGetValue(name, out var gate), $"{name} (released in v0.2.14.0) is no longer requested from Dalamud");
                ctx.Equal(signature, gate!.Signature, $"{name} signature");
            }
            foreach (var gate in env.Gates.Values)
                ctx.Check(gate.Name.StartsWith("Emptor.", StringComparison.Ordinal), $"{gate.Name} lacks the Emptor. prefix");
            env.Ipc.Dispose();
            var left = env.Gates.Values.Where(g => (g.Func ?? g.Action) is not null && !g.Unregistered).Select(g => g.Name).ToList();
            ctx.Check(left.Count == 0, $"Dispose leaves gates registered: {TestContext.Names(left)}");
        }, "Runs the real EmptorIpc constructor against a fake plugin interface: every old gate name, its type arguments and Func/Action kind.");

        yield return GeneralTests.T(A, "Public enums are append-only since v0.2.14.0", ctx =>
        {
            var now = IpcHarness.PublicEnums();
            foreach (var e in Golden().At("enums").EnumerateObject())
            {
                ctx.Check(now.TryGetValue(e.Name, out var values), $"public enum {e.Name} (in v0.2.14.0) is gone or no longer public");
                var old = e.Value.EnumerateArray().Select(v => (Name: v[0].GetString()!, Value: v[1].GetInt64())).ToList();
                ctx.Check(values!.Count >= old.Count, $"{e.Name} lost values: had {old.Count}, now {values.Count}");
                for (var i = 0; i < old.Count; i++)
                    ctx.Check(values[i] == old[i], $"{e.Name}[{i}] was {old[i].Name}={old[i].Value}, now {values[i].Name}={values[i].Value}");
                var max = old.Count == 0 ? long.MinValue : old.Max(v => v.Value);
                foreach (var added in values.Skip(old.Count))
                    ctx.Check(added.Value > max, $"{e.Name}.{added.Name}={added.Value} reuses or precedes a v0.2.14.0 value (max {max})");
            }
        }, "Names and numbers of every public enum in e6b2e88 keep their order; new values only go at the end with new numbers.");

        yield return GeneralTests.T(A, "Every StopReason is classified retryable or not", ctx =>
        {
            var runnerSet = ((IEnumerable<StopReason>)typeof(MarketBuyRunner).GetField("RetryableStopReasons", Any)!.GetValue(null)!).ToHashSet();
            var unclassified = Enum.GetValues<StopReason>().Where(r => !Retryable.ContainsKey(r)).ToList();
            ctx.Check(unclassified.Count == 0, $"StopReason value(s) {TestContext.Names(unclassified)} are not classified: decide whether "
                + "MarketBuyRunner retries the purchase once after it (RetryableStopReasons) and add it to IpcContractTests.Retryable");
            foreach (var r in Enum.GetValues<StopReason>())
                ctx.Check(Retryable[r].Retry == runnerSet.Contains(r), $"StopReason.{r}: classified {(Retryable[r].Retry ? "retryable" : "final")} "
                    + $"({Retryable[r].Why}) but MarketBuyRunner.RetryableStopReasons {(runnerSet.Contains(r) ? "retries" : "does not retry")} it");
        }, "Exhaustive over StopReason: a new value fails until someone decides whether a purchase is retried after it.");

        yield return GeneralTests.T(A, "Every user-facing enum value reads as words", ctx =>
        {
            foreach (var type in UserFacingEnums())
            {
                var phrases = new Dictionary<string, string>();
                foreach (var name in Enum.GetNames(type))
                {
                    var phrase = LogText.Readable(name);
                    ctx.Check(phrase.Length > 0 && !phrase.Any(char.IsUpper), $"{type.Name}.{name} reads \"{phrase}\" in log lines: give it a lower-case phrase in LogText.Readable");
                    ctx.Check(name.Count(char.IsUpper) < 2 || phrase.Contains(' ', StringComparison.Ordinal), $"{type.Name}.{name} reads \"{phrase}\": a multi-word name needs its words");
                    ctx.Check(phrases.TryAdd(phrase, name), $"{type.Name}.{name} and .{phrases.GetValueOrDefault(phrase)} both read \"{phrase}\"");
                    var line = LogText.StateAndReason(name, string.Empty);
                    ctx.Check(char.IsUpper(line[0]) && line.EndsWith('.') && !line.Contains(name, StringComparison.Ordinal) || name.Count(char.IsUpper) < 2 && line.Length > 1,
                        $"{type.Name}.{name}: the stop line reads \"{line}\"");
                }
            }
        }, "Every value of every enum whose name reaches the log through LogText (found in the IL) plus StopReason/OrderState/TripState/LegState.");

        yield return GeneralTests.T(A, "Enum fields keep their v5 spelling for every value", ctx =>
        {
            var env = IpcHarness.NewEnv();
            IpcHarness.SetPlayer(63, 63);
            var reasons = Enum.GetNames<StopReason>();
            foreach (var state in Enum.GetNames<OrderState>())
            {
                var id = "spell" + state.ToLowerInvariant();
                env.Add(IpcHarness.FixtureOrder(id, state, state.Length, reasons));
                var reply = IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", id));
                ctx.Equal(state.ToLowerInvariant(), reply.Str("state"), $"order state {state}");
                for (var i = 0; i < reasons.Length; i++)
                    ctx.Equal(reasons[i], reply.Str($"items[{i}].stoppedReason"), $"stoppedReason for StopReason.{reasons[i]} (v5 sends the PascalCase enum name)");
            }
            var cities = IpcJson.Parse("Emptor.GetCities", env.Call("Emptor.GetCities", null));
            for (var i = 0; i < cities.Array("").Count; i++)
                ctx.Check(Enum.GetNames<GameData.CityRouteKind>().Contains(cities.Str($"[{i}].route")), $"route {cities.Str($"[{i}].route")} is a CityRouteKind name");
        }, "stoppedReason is the PascalCase enum name and order state the lower-cased name, for every value incl. ones added after v5.");

        yield return GeneralTests.T(A, "IPC replies are read through one reporting accessor", ctx =>
        {
            var rng = new Random(4300);
            for (var n = 0; n < 500; n++)
            {
                var keys = Enumerable.Range(0, rng.Next(0, 5)).Select(k => $"k{rng.Next(0, 6)}").Distinct().ToList();
                var json = "{" + string.Join(",", keys.Select(k => $"\"{k}\":{{\"inner\":[{rng.Next(100)}]}}")) + "}";
                var reply = IpcJson.Parse("Emptor.Fake", json);
                var probe = $"k{rng.Next(0, 6)}";
                if (keys.Contains(probe))
                {
                    ctx.Check(reply.Long($"{probe}.inner[0]") >= 0, $"present path {probe}.inner[0] in {json}");
                    var ex = Catch(() => reply.Long($"{probe}.missing"));
                    ctx.Check(ex is IpcReplyException && ex.Message.Contains("'missing'", StringComparison.Ordinal) && ex.Message.Contains("inner", StringComparison.Ordinal),
                        $"a missing nested key names itself and the keys present: {ex?.Message}");
                    ex = Catch(() => reply.Long($"{probe}.inner[3]"));
                    ctx.Check(ex is IpcReplyException && ex.Message.Contains("1 entries", StringComparison.Ordinal), $"an index past the end says so: {ex?.Message}");
                    ex = Catch(() => reply.Str($"{probe}.inner"));
                    ctx.Check(ex is IpcReplyException && ex.Message.Contains("Array", StringComparison.Ordinal), $"a wrong JSON type says what it is: {ex?.Message}");
                }
                else
                {
                    var ex = Catch(() => reply.At(probe));
                    ctx.Check(ex is IpcReplyException && ex.Message.Contains($"'{probe}'", StringComparison.Ordinal)
                        && ex.Message.Contains("Emptor.Fake", StringComparison.Ordinal)
                        && (keys.Count == 0 ? ex.Message.Contains("none", StringComparison.Ordinal) : keys.All(k => ex.Message.Contains(k, StringComparison.Ordinal))),
                        $"missing key {probe} in {json}: {ex?.Message}");
                }
            }
            var direct = new List<string>();
            foreach (var m in IlMethod.AllMethods(typeof(IpcContractTests).Assembly).Where(m => m.DeclaringType != typeof(IpcJson)))
            {
                var il = new IlMethod(m);
                if (il.Instructions.Any(i => il.Callee(i) is { DeclaringType: { } t, Name: "GetProperty" } && t == typeof(JsonElement)))
                    direct.Add(IlMethod.Owner(m));
            }
            ctx.Check(direct.Count == 0, $"test code reads JsonElement keys directly (a missing key throws a bare KeyNotFoundException): {TestContext.Names(direct.Distinct())}; use IpcJson");
            var plugin = IlMethod.AllMethods(typeof(EmptorIpc).Assembly)
                .Where(m => m.DeclaringType?.Namespace == "Emptor.Testing")
                .Where(m => { var il = new IlMethod(m); return il.Instructions.Any(i => il.Callee(i) is { Name: "GetProperty" } c && c.DeclaringType == typeof(JsonElement)); })
                .Select(IlMethod.Owner).Distinct().ToList();
            if (plugin.Count > 0)
                ctx.Warn($"the plugin's own self-tests still call JsonElement.GetProperty in {plugin.Count} method(s): {string.Join(", ", plugin.Take(8))}");
        }, "Property test of IpcJson over random replies, plus an IL rule: no test reads a reply key except through it.");

        yield return GeneralTests.T(A, "Every field a self-test reads exists in some reply", ctx =>
        {
            var known = IpcShapes.All().Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (var m in IlMethod.AllMethods(typeof(EmptorIpc).Assembly).Where(m => m.DeclaringType?.FullName?.StartsWith("Emptor.Testing.GameSelfTests", StringComparison.Ordinal) == true))
            {
                var il = new IlMethod(m);
                for (var i = 1; i < il.Instructions.Count; i++)
                {
                    if (il.Callee(il.Instructions[i]) is not { } c)
                        continue;
                    var ps = c.GetParameters();
                    var readsKey = c.DeclaringType == typeof(JsonElement) && c.Name is "GetProperty" or "TryGetProperty"
                        || ps.Length >= 2 && ps[0].ParameterType == typeof(JsonElement) && ps[1].ParameterType == typeof(string);
                    if (!readsKey)
                        continue;
                    // "!e.TryGetProperty(..)" asserts absence: ldc.i4.0; ceq (or a brtrue in an && chain) right after the call.
                    var next = il.Instructions[Math.Min(i + 1, il.Instructions.Count - 1)].Op;
                    if (next == OpCodes.Brtrue || next == OpCodes.Brtrue_S
                        || next == OpCodes.Ldc_I4_0 && i + 2 < il.Instructions.Count && il.Instructions[i + 2].Op == OpCodes.Ceq)
                        continue;
                    // The key is parameter 1; later string literals (a label) sit nearer the call.
                    var later = ps.Skip(2).Count(p => p.ParameterType == typeof(string));
                    var name = Enumerable.Range(1, Math.Min(6, i)).Select(k => il.String(il.Instructions[i - k])).Where(s => s is not null).Skip(later).FirstOrDefault();
                    if (name is not null && !known.Contains(name))
                        missing.Add($"{IlMethod.Owner(m)} reads '{name}'");
                }
            }
            ctx.Check(missing.Count == 0, $"self-tests read reply fields no IPC reply has (they would throw or always fail): {TestContext.Names(missing.Distinct())}");
        }, "IL over the plugin's GameSelfTests: every literal key passed to GetProperty/TryGetProperty or a (JsonElement, string) helper is a real reply field.");
    }

    /// <summary>Whether MarketBuyRunner retries a purchase once after an item stops with this reason, and why.</summary>
    private static readonly Dictionary<StopReason, (bool Retry, string Why)> Retryable = new()
    {
        [StopReason.None] = (false, "never a stop"),
        [StopReason.QuantityMet] = (false, "success"),
        [StopReason.PriceExceeded] = (false, "the caller's limit"),
        [StopReason.NoListings] = (false, "nothing to buy"),
        [StopReason.BudgetExceeded] = (false, "the caller's budget"),
        [StopReason.Overshoot] = (false, "the caller's overshoot rule"),
        [StopReason.PromptMismatch] = (true, "an unexpected dialog is usually transient"),
        [StopReason.Blocked] = (false, "already waited out the block"),
        [StopReason.Cancelled] = (false, "the caller asked"),
        [StopReason.Indeterminate] = (true, "the confirm never showed; checked again"),
        [StopReason.ItemUnresolved] = (false, "a bad name stays bad"),
        [StopReason.OpenFailed] = (true, "the board may open on a second try"),
        [StopReason.SearchFailed] = (true, "a search can fail transiently"),
        [StopReason.NoBoardInZone] = (false, "travel already tried"),
        [StopReason.TravelFailed] = (false, "travel retries have their own budget"),
        [StopReason.UniqueHeld] = (false, "the game refuses a second unique item"),
    };

    /// <summary>Enums whose value names reach the log or chat through LogText, found in the IL, plus the reply states.</summary>
    private static List<Type> UserFacingEnums()
    {
        var found = new HashSet<Type> { typeof(StopReason), typeof(OrderState), typeof(TripState), typeof(LegState) };
        foreach (var m in IlMethod.AllMethods(typeof(EmptorIpc).Assembly))
        {
            var il = new IlMethod(m);
            for (var i = 0; i < il.Instructions.Count; i++)
            {
                if (il.Callee(il.Instructions[i]) is not { } c || c.DeclaringType != typeof(LogText))
                    continue;
                for (var k = Math.Max(0, i - 6); k < i; k++)
                {
                    var ins = il.Instructions[k];
                    if (ins.Op == OpCodes.Constrained && Resolve(m, ins) is { IsEnum: true } t && t.Assembly == typeof(EmptorIpc).Assembly)
                        found.Add(t);
                }
            }
        }
        return found.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }

    private static Type? Resolve(MethodBase m, IlInstruction ins)
    {
        try
        {
            return m.Module.ResolveType((int)ins.Operand, m.DeclaringType?.IsGenericType == true ? m.DeclaringType.GetGenericArguments() : null, null);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ---- fixtures ----------------------------------------------------------------------------------------------

    private static IpcJson? golden;

    public static IpcJson Golden()
        => golden ??= IpcJson.Parse(IpcHarness.GoldenFile, File.ReadAllText(Path.Combine(RepoRoot(), IpcHarness.GoldenFile)));

    public static List<IpcHarness.Step> GoldenSteps()
    {
        var g = Golden();
        var texts = g.Array("texts").Select(r => r.GetString()!).ToList();
        string? T(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : texts[e.GetInt32()];
        return g.Array("steps").Select(e => new IpcHarness.Step(e[0].GetString()!, e[1].GetString()!, T(e[2]), T(e[3])!, T(e[4]))).ToList();
    }

    /// <summary>The checkout root (the folder with Emptor.slnx), walking up from the test binary, then from the working folder.</summary>
    public static string RepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "Emptor.slnx")))
                    return d.FullName;
        }
        throw new InvalidOperationException($"no Emptor.slnx above {AppContext.BaseDirectory} or {Directory.GetCurrentDirectory()}");
    }

    public static T WithCulture<T>(CultureInfo culture, Func<T> body)
    {
        var (c, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            return body();
        }
        finally
        {
            CultureInfo.CurrentCulture = c;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    private static Exception? Catch(Action a)
    {
        try
        {
            a();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public static string Clip(string? s) => s is null ? "null" : s.Length <= 120 ? s : s[..120] + "...";
}

/// <summary>Structural JSON diff: missing / extra keys, JSON kind changes, value changes, key order.</summary>
internal static class JsonDiff
{
    public static List<string> Compare(string expected, string actual)
    {
        var diffs = new List<string>();
        JsonDocument? a = null, b = null;
        try
        {
            a = JsonDocument.Parse(expected);
            b = JsonDocument.Parse(actual);
        }
        catch (JsonException)
        {
            if (expected != actual)
                diffs.Add($"was {IpcContractTests.Clip(expected)}, now {IpcContractTests.Clip(actual)}");
            return diffs;
        }
        using (a)
        using (b)
            Walk(a.RootElement, b.RootElement, "$", diffs);
        if (diffs.Count == 0 && expected != actual)
            diffs.Add("same JSON values but different text (escaping or spacing)");
        return diffs;
    }

    private static void Walk(JsonElement a, JsonElement b, string path, List<string> diffs)
    {
        if (Kind(a) != Kind(b))
        {
            diffs.Add($"{path} was {Kind(a)} {IpcContractTests.Clip(a.GetRawText())}, now {Kind(b)} {IpcContractTests.Clip(b.GetRawText())}");
            return;
        }
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var ak = a.EnumerateObject().Select(p => p.Name).ToList();
                var bk = b.EnumerateObject().Select(p => p.Name).ToList();
                foreach (var k in ak.Except(bk))
                    diffs.Add($"{path}.{k} is gone");
                foreach (var k in bk.Except(ak))
                    diffs.Add($"{path}.{k} is new");
                if (ak.Intersect(bk).SequenceEqual(bk.Intersect(ak)) is false)
                    diffs.Add($"{path} key order changed: {string.Join(",", ak)} -> {string.Join(",", bk)}");
                var av = a.EnumerateObject().GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Value);
                var bv = b.EnumerateObject().GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First().Value);
                foreach (var k in ak.Intersect(bk))
                    Walk(av[k], bv[k], $"{path}.{k}", diffs);
                break;
            case JsonValueKind.Array:
                if (a.GetArrayLength() != b.GetArrayLength())
                    diffs.Add($"{path} had {a.GetArrayLength()} entries, now {b.GetArrayLength()}");
                for (var i = 0; i < Math.Min(a.GetArrayLength(), b.GetArrayLength()); i++)
                    Walk(a[i], b[i], $"{path}[{i}]", diffs);
                break;
            default:
                if (a.GetRawText() != b.GetRawText())
                    diffs.Add($"{path} was {IpcContractTests.Clip(a.GetRawText())}, now {IpcContractTests.Clip(b.GetRawText())}");
                break;
        }
    }

    private static string Kind(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False ? "boolean" : e.ValueKind.ToString().ToLowerInvariant();
}
