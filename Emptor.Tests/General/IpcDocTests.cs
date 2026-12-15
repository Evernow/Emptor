using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Text.RegularExpressions;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Ipc;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>README's IPC documentation against the code: names, fields per call, enum spellings, messages; and field naming across replies.</summary>
internal static class IpcDocTests
{
    private const string A = "IPC docs";
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>Same-meaning field names: at most one spelling of each group may appear across all replies.</summary>
    private static readonly string[][] Synonyms =
    {
        new[] { "worldHops", "sameRegionHops", "sameDatacenterHops", "crossDatacenterHops", "sameDcHops", "dcHops", "datacenterHops", "regionHops", "inRegionHops", "hops" },
        new[] { "crossRegionHops", "otherRegionHops", "interRegionHops", "regionChanges" },
        new[] { "datacenter", "dc", "dcName", "dataCenter", "datacentre" },
        new[] { "world", "worldName" },
        new[] { "region", "regionName" },
        new[] { "totalGilSpent", "gilSpent", "spentGil", "spent" },
        new[] { "requestedQuantity", "requested", "wanted", "quantityRequested" },
        new[] { "purchasedQuantity", "bought", "purchased", "boughtQuantity" },
        new[] { "maxUnitPrice", "maxPrice", "priceLimit", "unitPriceLimit" },
        new[] { "missingQuantity", "missingUnits" },
        new[] { "etaUtc", "eta", "etaTime" },
        new[] { "stops", "stopCount" },
    };

    /// <summary>Naming differences already in a released reply; renaming them would break callers. Reported, not failed.</summary>
    private static readonly (string A, string B, string Why)[] KnownSynonymPairs =
    {
        ("totalGilSpent", "gilSpent", "v5 order items say totalGilSpent; v6 trip items say gilSpent"),
        ("requestedQuantity", "requested", "v5 order items vs v6 trip items"),
        ("requestedQuantity", "wanted", "v5 order items vs v6 trip missing[]"),
        ("requested", "wanted", "v6 trip items vs trip missing[]"),
        ("purchasedQuantity", "bought", "v5 order items vs v6 trip items"),
        ("missingQuantity", "missingUnits", "v6 unplannable[] (per item) vs estimate (total)"),
    };

    /// <summary>A field name sent with two JSON types in released replies.</summary>
    private static readonly (string Name, string Why)[] KnownKindClashes =
    {
        ("hq", "v5: a purchase's hq is a boolean, a LookupPrices level's hq an object of prices"),
        ("purchases", "v5 order items list purchases; the v6 estimate counts them"),
    };

    /// <summary>Reply objects with an itemId whose item name field is "name" (v6 trip missing[]).</summary>
    private static readonly string[] KnownBareName = { "itemId,name,wanted,bought,reason,cheapestSeenPrice,cheapestSeenWorld" };

    /// <summary>Reply fields README does not document yet (README is not edited by tests; these are reported).</summary>
    private static readonly Dictionary<string, string[]> KnownUndocumented = new()
    {
        ["Emptor.SubmitOrder"] = new[] { "clientRequestId", "startedUtc", "finishedUtc", "totalGilBudget" },
        ["Emptor.GetOrder"] = new[] { "clientRequestId", "startedUtc", "finishedUtc", "totalGilBudget" },
        ["Emptor.SubmitTravel"] = new[] { "startedUtc", "finishedUtc", "totalGilBudget" },
        ["Emptor.PlanTrip"] = new[] { "message" },
        ["Emptor.EstimateTrip"] = new[] { "state", "message", "startWorld", "endLocation", "pending", "items" },
    };

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T(A, "Same-meaning fields share one name across replies", ctx =>
        {
            var fields = IpcShapes.All();
            ctx.Check(fields.Select(f => f.Call).Distinct().Count() >= 10, $"reply shapes found for {fields.Select(f => f.Call).Distinct().Count()} calls");
            var names = fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            var bad = new List<string>();
            foreach (var group in Synonyms)
            {
                var used = group.Where(names.Contains).ToList();
                for (var i = 0; i < used.Count; i++)
                    for (var j = i + 1; j < used.Count; j++)
                        if (!KnownSynonymPairs.Any(k => k.A == used[i] && k.B == used[j] || k.A == used[j] && k.B == used[i]))
                            bad.Add($"'{used[i]}' ({Where(fields, used[i])}) and '{used[j]}' ({Where(fields, used[j])}) mean the same");
            }
            foreach (var g in fields.Where(f => f.Kind != "any").GroupBy(f => f.Name))
            {
                var kinds = g.Select(f => f.Kind).Distinct().ToList();
                if (kinds.Count > 1 && KnownKindClashes.All(k => k.Name != g.Key))
                    bad.Add($"'{g.Key}' is sent as {string.Join(" and ", g.GroupBy(f => f.Kind).Select(k => $"{k.Key} ({k.First().Call})"))}");
            }
            // An object that names an item by id names it "itemName", like every other reply.
            foreach (var shape in AnonymousShapes().Where(s => s.Contains("itemId") && s.Contains("name")).Select(s => string.Join(",", s)).Distinct())
                if (!KnownBareName.Contains(shape))
                    bad.Add($"a reply object with itemId calls the item's name 'name' ({shape}): use itemName");
            ctx.Check(bad.Count == 0, string.Join("; ", bad));
            foreach (var k in KnownSynonymPairs.Where(k => names.Contains(k.A) && names.Contains(k.B)))
                ctx.Note($"known: {k.A} / {k.B} ({k.Why})");
        }, "Over every reply shape in EmptorIpc's IL: synonym groups use one spelling, a name keeps one JSON type, item objects say itemName.");

        yield return GeneralTests.T(A, "Every field README documents for a call is in its reply, and back", ctx =>
        {
            var failures = new List<string>();
            var requestKeys = RequestKeys();
            foreach (var (call, strict, loose) in DocumentedFields(Readme()))
            {
                var code = IpcShapes.Of(call).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var top = IpcShapes.TopLevel(call);
                ctx.Check(code.Count > 0 && top.Count > 0, $"no reply shape found for {call}");
                foreach (var f in strict.Where(f => !code.Contains(f) && !requestKeys.Contains(f)))
                    failures.Add($"README documents '{f}' for {call}, which never sends it");
                var known = KnownUndocumented.GetValueOrDefault(call) ?? Array.Empty<string>();
                foreach (var f in top.Where(f => !loose.Contains(f) && !known.Contains(f)))
                    failures.Add($"{call} sends '{f}', which README does not document for it");
                foreach (var f in known.Where(f => loose.Contains(f) || !top.Contains(f)))
                    failures.Add($"{call}: '{f}' is listed as undocumented but is {(loose.Contains(f) ? "documented now" : "not sent")}: drop it from KnownUndocumented");
                if (known.Length > 0)
                    ctx.Note($"{call}: README does not document {string.Join(", ", known)}");
            }
            ctx.Check(failures.Count == 0, string.Join("; ", failures));
        }, "Per call: README's reply examples and field lists against the fields the code's reply objects carry.");

        yield return GeneralTests.T(A, "Every name README's IPC sections mention exists in code", ctx =>
        {
            var env = IpcHarness.NewEnv();
            var known = KnownNames(env);
            var unknown = new List<string>();
            foreach (var (token, line) in Spans(IpcSections(Readme())))
            {
                var t = token.Trim().Trim('"');
                if (t.StartsWith("Emptor.", StringComparison.Ordinal))
                {
                    if (t != "Emptor." && !env.Gates.ContainsKey(t))
                        unknown.Add($"gate {t} (line {line})");
                    continue;
                }
                if (t.StartsWith('{') || t.StartsWith('['))
                {
                    foreach (Match k in Regex.Matches(t, "\"(\\w+)\"\\s*:"))
                        if (!known.Contains(k.Groups[1].Value))
                            unknown.Add($"'{k.Groups[1].Value}' in {t} (line {line})");
                    continue;
                }
                var ident = Regex.Match(t, "^([A-Za-z][A-Za-z0-9]*)(\\[\\])?$");
                if (ident.Success)
                {
                    if (!known.Contains(ident.Groups[1].Value) && !NotCode.Contains(ident.Groups[1].Value))
                        unknown.Add($"'{t}' (line {line})");
                    continue;
                }
                if (IsMessage(t) && !MessageInCode(t))
                    unknown.Add($"message '{t}' (line {line})");
            }
            ctx.Check(unknown.Count == 0, $"README names things the code doesn't have: {string.Join("; ", unknown)}");
        }, "Every backticked gate, field, enum value and request value in README's IPC/Trip/Prices sections, and every documented message text.");

        yield return GeneralTests.T(A, "README's gate table matches the registrations", ctx =>
        {
            var env = IpcHarness.NewEnv();
            var rows = Regex.Matches(Readme(), "^\\| `(Emptor\\.\\w+)`(?: / `(\\w+)`)?(?: / `(\\w+)`)? \\| `([^`]+)` \\|", RegexOptions.Multiline);
            var listed = new HashSet<string>();
            foreach (Match row in rows)
            {
                var names = new List<string> { row.Groups[1].Value };
                names.AddRange(new[] { row.Groups[2], row.Groups[3] }.Where(g => g.Success).Select(g => "Emptor." + g.Value));
                foreach (var name in names)
                {
                    listed.Add(name);
                    ctx.Check(env.Gates.TryGetValue(name, out var gate), $"README's gate table lists {name}, which is not registered");
                    ctx.Equal(row.Groups[4].Value.Replace(" ", "", StringComparison.Ordinal), gate!.Signature, $"README signature of {name}");
                }
            }
            var missing = env.Gates.Keys.Where(g => !listed.Contains(g)).ToList();
            ctx.Check(missing.Count == 0, $"registered but not in README's gate table: {TestContext.Names(missing)}");
            var version = Regex.Match(Readme(), "`Emptor.ApiVersion` \\| `Func<int>` \\| currently `(\\d+)`");
            ctx.Equal(EmptorApi.Current.ToString(System.Globalization.CultureInfo.InvariantCulture), version.Groups[1].Value, "README's 'currently N' ApiVersion");
        }, "Every gate row: the name is registered and the signature equals the one Dalamud sees; every registered gate has a row.");

        yield return GeneralTests.T(A, "README spells every enum value as replies send it", ctx =>
        {
            var emitted = EmittedSpellings();
            var tokens = Spans(IpcSections(Readme())).Select(s => (Token: s.Token.Trim().Trim('"'), s.Line)).ToList();
            var all = emitted.Values.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);
            var fieldNames = IpcShapes.All().Select(f => f.Name).Concat(RequestKeys()).ToHashSet(StringComparer.Ordinal);
            var bad = new List<string>();
            foreach (var (token, line) in tokens)
            {
                // A field name that happens to match a value ("overshoot" the request key vs StopReason.Overshoot) is not a value.
                if (all.Contains(token) || fieldNames.Contains(token) || !all.Contains(token, StringComparer.OrdinalIgnoreCase))
                    continue;
                var fields = emitted.Where(e => e.Value.Contains(token, StringComparer.OrdinalIgnoreCase))
                    .Select(e => $"{e.Key} sends '{e.Value.First(v => string.Equals(v, token, StringComparison.OrdinalIgnoreCase))}'");
                bad.Add($"README line {line} writes '{token}' but {string.Join(", ", fields)}");
            }
            var readmeTokens = tokens.Select(t => t.Token).ToHashSet(StringComparer.Ordinal);
            foreach (var field in new[] { "stoppedReason", "failureReason", "order state", "trip state", "leg state", "route", "endLocation" })
            {
                var undocumented = emitted[field].Where(v => !readmeTokens.Contains(v)).ToList();
                if (undocumented.Count > 0)
                    bad.Add($"{field} values README never lists: {string.Join(", ", undocumented)}");
            }

            // "`stoppedReason` ... PascalCase (unlike `state`, which is lowercased)": each casing word binds to the field named just before it.
            var fieldKeys = new Dictionary<string, string[]>
            {
                ["stoppedReason"] = new[] { "stoppedReason" }, ["state"] = new[] { "order state", "trip state", "leg state" },
                ["route"] = new[] { "route" }, ["endLocation"] = new[] { "endLocation" },
            };
            var casing = new Dictionary<string, Func<string, bool>>
            {
                ["PascalCase"] = v => char.IsUpper(v[0]) && !v.Contains('_'),
                ["camelCase"] = v => char.IsLower(v[0]) && !v.Contains('_'),
                ["lowercased"] = v => v == v.ToLowerInvariant(),
                ["lower-case"] = v => v == v.ToLowerInvariant(),
            };
            var claims = 0;
            foreach (var line in IpcSections(Readme()).Split('\n'))
            {
                foreach (Match claim in Regex.Matches(line, string.Join("|", casing.Keys)))
                {
                    var field = Regex.Matches(line[..claim.Index], "`(\\w+)`").Select(m => m.Groups[1].Value).LastOrDefault(fieldKeys.ContainsKey);
                    if (field is null)
                        continue;
                    claims++;
                    foreach (var key in fieldKeys[field])
                    {
                        var off = emitted[key].Where(v => !casing[claim.Value](v)).ToList();
                        if (off.Count > 0)
                            bad.Add($"README says `{field}` is {claim.Value}, but {key} sends {string.Join(", ", off)}");
                    }
                }
            }
            ctx.Check(bad.Count == 0, string.Join("; ", bad));
            ctx.Note($"{claims} casing claim(s) in README checked");
        }, "Replies are built for every value of every enum they carry; README tokens matching one ignoring case must match exactly, every value is listed, casing claims hold.");
    }

    private static string Where(List<IpcField> fields, string name) => string.Join(", ", fields.Where(f => f.Name == name).Select(f => f.Call).Distinct());

    /// <summary>Property-name sets of every anonymous reply object EmptorIpc builds.</summary>
    private static IEnumerable<List<string>> AnonymousShapes()
    {
        foreach (var m in IlMethod.AllMethods(typeof(EmptorIpc).Assembly).Where(m => InIpc(m.DeclaringType)))
        {
            var il = new IlMethod(m);
            foreach (var ins in il.Instructions.Where(i => i.Op == OpCodes.Newobj))
                if (il.Callee(ins) is { DeclaringType: { } t } && IpcShapes.IsAnonymous(t))
                    yield return t.GetProperties().Select(p => p.Name).ToList();
        }
    }

    private static bool InIpc(Type? t)
    {
        for (; t is not null; t = t.DeclaringType)
            if (t == typeof(EmptorIpc))
                return true;
        return false;
    }

    // ---- README ----------------------------------------------------------------------------------------------

    private static string? readme;

    public static string Readme() => readme ??= File.ReadAllText(Path.Combine(IpcContractTests.RepoRoot(), "README.md")).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Between(string text, string start, string? end)
    {
        var a = text.IndexOf(start, StringComparison.Ordinal);
        if (a < 0)
            throw new IpcReplyException($"README has no '{start}' (the doc tests look for it)");
        var b = end is null ? -1 : text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        return b < 0 ? text[a..] : text[a..b];
    }

    /// <summary>README's IPC API, Trip API and Prices sections, other lines blanked so line numbers stay README's own.</summary>
    public static string IpcSections(string text)
    {
        var lines = text.Split('\n');
        var keep = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("## ", StringComparison.Ordinal))
                keep = lines[i] is "## IPC API" or "## Trip API" or "## Prices";
            if (!keep)
                lines[i] = string.Empty;
        }
        return string.Join('\n', lines);
    }

    /// <summary>Every inline code span outside fenced blocks (spans may wrap lines), and every key of fenced JSON (as {"key":0}), with its README line.</summary>
    public static IEnumerable<(string Token, int Line)> Spans(string text)
    {
        var lines = text.Split('\n');
        var fenced = false;
        var prose = new string[lines.Length];
        var result = new List<(string, int)>();
        for (var i = 0; i < lines.Length; i++)
        {
            prose[i] = string.Empty;
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }
            if (fenced)
            {
                foreach (Match k in Regex.Matches(lines[i], "\"(\\w+)\"\\s*:"))
                    result.Add(("{\"" + k.Groups[1].Value + "\":0}", i + 1));
                continue;
            }
            prose[i] = lines[i];
        }
        var joined = string.Join('\n', prose);
        foreach (Match m in Regex.Matches(joined, "`([^`]+)`"))
            result.Add((Regex.Replace(m.Groups[1].Value, "\\s+", " "), joined[..m.Index].Count(c => c == '\n') + 1));
        return result.OrderBy(r => r.Item2);
    }

    private static IEnumerable<string> Keys(string text) => Regex.Matches(text, "\"(\\w+)\"\\s*:").Select(m => m.Groups[1].Value);

    /// <summary>Request keys every handler reads (request DTO properties and keys read straight from the JSON).</summary>
    private static HashSet<string> RequestKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in typeof(EmptorIpc).GetNestedTypes(Any).Where(t => t.Name.Contains("Request", StringComparison.Ordinal) || t.Name.EndsWith("ItemDto", StringComparison.Ordinal)))
            keys.UnionWith(t.GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)));
        foreach (var m in IlMethod.AllMethods(typeof(EmptorIpc).Assembly).Where(m => InIpc(m.DeclaringType)))
        {
            var il = new IlMethod(m);
            for (var i = 1; i < il.Instructions.Count; i++)
                if (il.Callee(il.Instructions[i]) is { Name: "TryGetProperty" } && il.String(il.Instructions[i - 2]) is { } key)
                    keys.Add(key);
        }
        return keys;
    }

    /// <summary>
    /// The fields README documents for each call's reply. Strict: field-like names only (no enum values), for
    /// README-to-code; loose: every backticked word and JSON key, for code-to-README.
    /// </summary>
    private static IEnumerable<(string Call, HashSet<string> Strict, HashSet<string> Loose)> DocumentedFields(string text)
    {
        var spell = EmittedSpellings().Values.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);
        var gates = IpcHarness.NewEnv().Gates.Keys.Select(g => g["Emptor.".Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        (string, HashSet<string>, HashSet<string>) Doc(string call, string section, IEnumerable<string>? extra = null)
        {
            var keys = Keys(section).Concat(extra ?? Enumerable.Empty<string>()).ToList();
            var idents = Regex.Matches(section, "`(\\w+)(?:\\[\\])?`").Select(m => m.Groups[1].Value).Where(t => char.IsLower(t[0]) && !gates.Contains(t)).ToList();
            return (call, idents.Where(t => !spell.Contains(t)).Concat(keys).ToHashSet(StringComparer.Ordinal), idents.Concat(keys).ToHashSet(StringComparer.Ordinal));
        }

        var order = Between(text, "### Order result", "### Errors");
        var errors = Between(text, "### Errors", "### Example caller");
        var rejection = Keys(Between(errors, "**`SubmitOrder` rejection**", "|")).ToList();
        yield return Doc("Emptor.SubmitOrder", order, rejection);
        yield return Doc("Emptor.GetOrder", order, rejection);
        yield return Doc("Emptor.SubmitTravel", order + Between(text, "### Travel only", "## Trip API"), rejection);
        var cities = Regex.Match(Between(text, "| `Emptor.GetCities`", "\n"), "\\{([^}]*)\\}").Groups[1].Value;
        yield return Doc("Emptor.GetCities", string.Empty, cities.Split(',').Select(s => s.Trim()));
        var prices = Between(text, "## Prices", "## Status");
        yield return Doc("Emptor.LookupPrices", Between(prices[prices.IndexOf("The reply carries", StringComparison.Ordinal)..], "```json", "\n```\n"),
            Regex.Matches(prices, "per-\\*\\*item\\*\\* `(\\w+)`|Reply-level `(\\w+)`").SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }).Where(v => v.Length > 0));
        yield return Doc("Emptor.ParseList", Between(text, "**ParseList**", "\n\n"));
        var estimate = Between(text, "**Estimate**", "**SubmitTrip**");
        var plan = Between(text, "**Plan reply**", "\n\n");
        yield return Doc("Emptor.PlanTrip", plan, Keys(Between(estimate, "```json", "\n```\n")).Append("estimate"));
        yield return Doc("Emptor.EstimateTrip", estimate);
        var trip = Between(text, "**Trip reply**", "`PauseTrip`, `ResumeTrip`");
        // A trip's legs carry the plan's leg items ("items": [ ... ] in the example).
        var legItems = Regex.Matches(plan, "`(\\w+)`").Select(m => m.Groups[1].Value).Intersect(IpcShapes.Of("Emptor.GetTrip").Select(f => f.Name));
        yield return Doc("Emptor.SubmitTrip", trip, legItems);
        yield return Doc("Emptor.GetTrip", trip, legItems);
        yield return Doc("Emptor.GetCheapestPerWorld", Between(text, "### Cheapest listings per world", "## Status"));
    }

    /// <summary>Words in backticks that are not Emptor names: Dalamud's own types, JSON literals.</summary>
    private static readonly HashSet<string> NotCode = new(StringComparer.Ordinal) { "IpcNotReadyError", "true", "false", "null", "bool", "int", "string" };

    private static bool IsMessage(string t) => t.Contains(' ', StringComparison.Ordinal) && Regex.IsMatch(t, "^[A-Z<]") && !t.StartsWith("Func", StringComparison.Ordinal);

    private static readonly string Ellipsis = ((char)0x2026).ToString();

    private static HashSet<string>? literals;

    /// <summary>Every fragment of a README message between placeholders (an ellipsis or &lt;x&gt;) appears in one of the plugin's string literals.</summary>
    private static bool MessageInCode(string message)
    {
        literals ??= IlMethod.AllMethods(typeof(EmptorIpc).Assembly)
            .SelectMany(m => { var il = new IlMethod(m); return il.Instructions.Select(il.String).OfType<string>(); })
            .ToHashSet(StringComparer.Ordinal);
        var fragments = Regex.Split(message, Regex.Escape(Ellipsis) + "|<[^>]+>|\\.\\.\\.").Select(f => f.Trim()).Where(f => f.Length >= 3);
        return fragments.All(f => literals.Any(l => l.Contains(f, StringComparison.Ordinal)));
    }

    /// <summary>Every name a README token may legitimately be: gate, request or reply field, enum spelling, accepted value, setting.</summary>
    private static HashSet<string> KnownNames(IpcHarness.Env env)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        known.UnionWith(IpcShapes.All().Select(f => f.Name));
        known.UnionWith(env.Gates.Keys.Select(g => g["Emptor.".Length..]));
        foreach (var t in typeof(EmptorIpc).GetNestedTypes(Any))
            known.UnionWith(t.GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)));
        // Keys the handlers read straight from the JSON ("planId", "onlyLeg", "text").
        foreach (var m in IlMethod.AllMethods(typeof(EmptorIpc).Assembly).Where(m => InIpc(m.DeclaringType)))
        {
            var il = new IlMethod(m);
            known.UnionWith(il.Instructions.Select(il.String).OfType<string>().Where(s => Regex.IsMatch(s, "^[a-z][A-Za-z]+$")));
        }
        known.UnionWith(EmittedSpellings().Values.SelectMany(v => v));
        foreach (var e in new[] { typeof(TripPreset), typeof(TripEndLocation), typeof(ReturnFallback), typeof(PriceScope), typeof(QualityFilter), typeof(OvershootPolicy) })
            foreach (var n in Enum.GetNames(e))
                known.UnionWith(new[] { n, char.ToLowerInvariant(n[0]) + n[1..], n.ToLowerInvariant() });
        foreach (var token in Spans(IpcSections(Readme())).Select(s => s.Token.Trim().Trim('"')).Where(t => Regex.IsMatch(t, "^[A-Za-z-]+$")))
        {
            var accepted = EmptorIpc.ParsePreset(token) is not null || EmptorIpc.ParseEnd(token) is not null || EmptorIpc.ParseFallback(token) is not null
                || RegionRules.IdOf(token) != 0 || MarketCities.Resolve(token) is { } c && (c.Key == token || c.Display == token)
                || Parses("ParseQuality", token, QualityFilter.Either) || Parses("ParseOvershoot", token, OvershootPolicy.Allow);
            if (accepted)
                known.Add(token);
        }
        known.UnionWith(typeof(Configuration).GetProperties().Select(p => p.Name));
        return known;
    }

    /// <summary>The parser maps the token to something other than its fallback, or the token names the fallback itself.</summary>
    private static bool Parses<T>(string method, string token, T fallback) where T : struct, Enum
    {
        var r = (T)typeof(EmptorIpc).GetMethod(method, Any)!.Invoke(null, new object?[] { token })!;
        return !r.Equals(fallback) || string.Equals(token, fallback.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, List<string>>? emitted;

    /// <summary>
    /// For each enum-valued reply field, every spelling the code sends, found by building replies for every value:
    /// GetOrder over every StopReason and OrderState, GetCities, a trip in every state with every leg state and end.
    /// </summary>
    public static Dictionary<string, List<string>> EmittedSpellings()
    {
        if (emitted is not null)
            return emitted;
        var result = new Dictionary<string, List<string>>();
        void Add(string field, string value)
        {
            if (!result.TryGetValue(field, out var l))
                result[field] = l = new List<string>();
            if (!l.Contains(value))
                l.Add(value);
        }

        var env = IpcHarness.NewEnv();
        IpcHarness.SetPlayer(63, 63);
        foreach (var state in Enum.GetNames<OrderState>())
        {
            env.Add(IpcHarness.FixtureOrder("emit" + state, state, 5, Enum.GetNames<StopReason>()));
            var reply = IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", "emit" + state));
            Add("order state", reply.Str("state"));
            for (var i = 0; i < reply.Array("items").Count; i++)
                Add("stoppedReason", reply.Str($"items[{i}].stoppedReason"));
        }
        foreach (var why in Enum.GetValues<TravelFailure>())
        {
            var o = env.Add(IpcHarness.FixtureOrder("emit" + why, "Failed", 6, Array.Empty<string>()));
            o.FailureReason = why;
            Add("failureReason", IpcJson.Parse("Emptor.GetOrder", env.Call("Emptor.GetOrder", "emit" + why)).Str("failureReason"));
        }
        var cities = IpcJson.Parse("Emptor.GetCities", env.Call("Emptor.GetCities", null));
        for (var i = 0; i < cities.Array("").Count; i++)
            Add("route", cities.Str($"[{i}].route"));
        var rng = new Random(4500);
        foreach (var ts in Enum.GetValues<TripState>())
        {
            foreach (var end in Enum.GetValues<TripEndLocation>())
            {
                var trip = IpcJson.Parse("Emptor.GetTrip", IpcTrips.TripReply(IpcTrips.RandomTrip(rng, ts, end), null, null));
                Add("trip state", trip.Str("state"));
                Add("endLocation", trip.Str("endLocation"));
                for (var i = 0; i < trip.Array("legs").Count; i++)
                {
                    Add("leg state", trip.Str($"legs[{i}].state"));
                    for (var k = 0; k < trip.Array($"legs[{i}].items").Count; k++)
                    {
                        Add("confidence", trip.Str($"legs[{i}].items[{k}].confidence"));
                        Add("quality", trip.Str($"legs[{i}].items[{k}].quality"));
                    }
                }
            }
        }
        return emitted = result;
    }
}
