using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Emptor.Buying;
using Emptor.GameData;
using Emptor.Logging;
using Emptor.Planning;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>Log and message wording: no repeats, no raw identifiers, no "the The", no full paths.</summary>
internal static class LoggingText
{
    private static readonly Regex TheThe = new(@"\bthe\s+the\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Hump = new(@"[a-z][A-Z]", RegexOptions.CultureInvariant);
    private static readonly Regex Glued = new(@"\b(?=\w*[A-Za-z])(?=\w*\d)\w+\b", RegexOptions.CultureInvariant);
    private static readonly Regex Word = new(@"[A-Za-z']+", RegexOptions.CultureInvariant);

    private static Assembly Plugin => typeof(LogText).Assembly;

    // Reply members whose v0.2.14.0 wording (raw condition names included) is part of the old IPC contract.
    private static readonly (string Type, string Member, string[] Calls)[] FrozenReplyTexts =
    {
        ("OrderDto", "Message", new[] { "Emptor.SubmitOrder", "Emptor.GetOrder" }),
    };

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Logging", "State lines never repeat a word or echo the state", ctx =>
        {
            var states = StateEnums().SelectMany(e => Enum.GetNames(e)).Distinct().ToList();
            ctx.Check(states.Count > 0, "no enum reaching LogText.StateAndReason was found in the IL");
            var reasons = Literals().Concat(states.SelectMany(Restatements)).Append(string.Empty).Distinct().ToList();
            var n = 0;
            foreach (var s in states)
            {
                var phrase = LogText.Readable(s);
                foreach (var r in reasons)
                {
                    var line = LogText.StateAndReason(s, r);
                    n++;
                    var what = $"StateAndReason(\"{s}\", \"{r}\") = \"{line}\"";
                    ctx.Check(line.Trim().Length > 0, $"empty line: {what}");
                    ctx.Check(Doubles(line) <= Doubles(r) + Seam(line, r), $"a word repeated back-to-back: {what}");
                    if (Squash(r).StartsWith(Squash(phrase), StringComparison.Ordinal) || Squash(r).StartsWith(Squash(s), StringComparison.Ordinal))
                        ctx.Check(Count(line, phrase) <= Math.Max(1, Count(r, phrase)), $"the state is said twice: {what}");
                    if (Hump.IsMatch(s))
                        ctx.Check(!line.Contains(s, StringComparison.Ordinal) || r.Contains(s, StringComparison.Ordinal), $"the raw state name is in the line: {what}");
                }
            }
            ctx.Note($"{states.Count} states x {reasons.Count} reasons = {n} lines");
        }, "Every value of every enum the plugin passes to LogText.StateAndReason (found in the IL) with every string literal in the plugin and every restatement of the state: no word twice in a row, the state not said again when the reason already says it, no raw enum name.");

        yield return GeneralTests.T("Logging", "Every enum name that reaches a message reads as words", ctx =>
        {
            var values = StateEnums().Concat(TextEnums()).Distinct()
                .SelectMany(e => Enum.GetNames(e).Select(v => (Enum: e.Name, Value: v)))
                .Concat(GameStateFlags())
                .Distinct().ToList();
            foreach (var (e, v) in values)
            {
                var phrase = LogText.Readable(v);
                var what = $"{e}.{v} -> \"{phrase}\"";
                ctx.Check(phrase.Trim().Length > 0, $"empty phrase: {what}");
                ctx.Check(phrase != v || !Hump.IsMatch(v), $"the raw identifier: {what}");
                ctx.Check(!Hump.IsMatch(phrase), $"still camel-case: {what}");
                ctx.Check(!Glued.IsMatch(phrase), $"letters and digits glued together: {what}");
            }
            ctx.Note($"{values.Count} enum values");
        }, "Exhaustive over the enums whose names reach LogText (found in the IL) and the game conditions GameState reports by name: each maps to lower-case words, never the raw identifier, camel-case or digits glued to a word.");

        yield return GeneralTests.T("Logging", "Place names composed with 'the' never read 'the The'", ctx =>
        {
            var names = PlaceNames().ToList();
            var opts = new EstimatorTimings();
            var n = 0;
            foreach (var name in names)
            {
                foreach (var line in Composed(name, opts))
                {
                    n++;
                    ctx.Check(!TheThe.IsMatch(line), $"\"{line}\" (name \"{name}\")");
                }
            }
            foreach (var (district, label) in DistrictLabels())
            {
                n++;
                ctx.Check(!TheThe.IsMatch(label), $"\"{label}\" (district {district})");
                ctx.Check(!Regex.IsMatch(label, $@"\b{Regex.Escape(district)}\b"), $"the raw district word \"{district}\" in \"{label}\"");
            }

            // Every place a literal ending in "the " is followed by a formatted string must be exercised above.
            var covered = new HashSet<string> { "MarketBuyRunner.BoardName", "BoardChooser.Reason", "ReturnPlanner.Address", "ReturnPlanner.Plan" };
            var sites = ArticleSites().ToList();
            foreach (var site in sites)
                ctx.Check(covered.Contains(site.Owner), $"{site.Owner} writes \"{site.Literal}\" before a name: add it to this test's composers");
            ctx.Note($"{names.Count} names, {n} lines; article sites: {string.Join(", ", sites.Select(s => s.Owner).Distinct())}");
        }, "Every city, alias, aethernet and housing name in the plugin's tables, plain and with a leading 'The', through every message that puts 'the' before a name (BoardName, the board chooser's reason, the way-back labels); an IL scan makes sure no other such message exists.");

        yield return GeneralTests.T("Logging", "No full file path reaches a log line, chat or the window", ctx =>
        {
            var (violations, flow) = LoggingFlow.Analyze(Plugin);
            var paths = violations.Where(v => (v.Bits & LoggingFlow.PathBit) != 0 && !Testing(v.Namespace)).ToList();
            ctx.Check(paths.Count == 0, $"{paths.Count} place(s) show a full path (use Path.GetFileName or a folder-relative name):\n" + string.Join("\n", paths));
            ctx.Note($"{flow.Methods} methods analysed, {flow.Skipped} skipped");
        }, "IL data flow over the whole plugin: values from Path.Combine, FullName, the plugin config folder, GetFolderPath and similar never reach the plugin log, a log delegate, chat, a notification or ImGui text without going through Path.GetFileName (or another name-only call).");

        yield return GeneralTests.T("Logging", "No raw enum name reaches a log line, chat or a reply text", ctx =>
        {
            var (violations, flow) = LoggingFlow.Analyze(Plugin);
            var enums = violations.Where(v => (v.Bits & LoggingFlow.EnumBit) != 0 && !Testing(v.Namespace)).ToList();
            // Old reply texts stay as v0.2.14.0 sent them, raw names included. Exempt only while the golden
            // contract test pins the member: every frozen call's golden replies must carry it.
            var golden = IpcContractTests.GoldenSteps();
            foreach (var (type, member, calls) in FrozenReplyTexts)
            {
                var key = $"\"{char.ToLowerInvariant(member[0])}{member[1..]}\":";
                ctx.Check(calls.All(c => golden.Any(s => s.Call == c && s.Reply.Contains(key, StringComparison.Ordinal))),
                    $"{type}.{member} is exempt as a frozen reply text, but the golden fixture doesn't pin it for {string.Join(", ", calls)}");
            }
            var exempt = enums.Where(v => FrozenReplyTexts.Any(f => v.Sink == $"IPC reply {f.Type}.{f.Member}")).ToList();
            enums = enums.Except(exempt).ToList();
            ctx.Check(enums.Count == 0, $"{enums.Count} place(s) put an enum's ToString() into a message (use LogText.Readable):\n" + string.Join("\n", enums));
            ctx.Note($"{flow.Methods} methods analysed, {flow.Skipped} skipped, {exempt.Count} frozen reply text(s) exempt");
        }, "IL data flow over the whole plugin: an enum value turned into text (ToString, interpolation, boxing into string.Format) never reaches the plugin log, a log delegate, chat, a notification or a free-text IPC reply member without LogText.Readable / StateAndReason. Only reply members frozen as v0.2.14.0, and pinned by the golden contract test, are exempt.");
    }

    // ---- inputs -------------------------------------------------------------------

    /// <summary>Enums whose ToString() is passed to LogText.StateAndReason.</summary>
    private static IEnumerable<Type> StateEnums() => EnumsFeeding("StateAndReason");

    /// <summary>Enums whose ToString() is passed to any LogText method.</summary>
    private static IEnumerable<Type> TextEnums() => EnumsFeeding(null);

    private static IEnumerable<Type> EnumsFeeding(string? method)
    {
        var found = new HashSet<Type>();
        foreach (var m in IlMethod.AllMethods(Plugin))
        {
            var il = new IlMethod(m);
            var pending = new List<Type>();
            for (var i = 0; i < il.Instructions.Count; i++)
            {
                var x = il.Instructions[i];
                if (x.Op == OpCodes.Constrained && Resolve(il, (int)x.Operand) is { IsEnum: true } t
                    && i + 1 < il.Instructions.Count && il.Callee(il.Instructions[i + 1]) is { Name: "ToString" })
                    pending.Add(t);
                if (x.Op == OpCodes.Box && Resolve(il, (int)x.Operand) is { IsEnum: true } b)
                    pending.Add(b);
                if (il.Callee(x) is { DeclaringType.Name: "LogText" } c && (method is null || c.Name == method))
                {
                    found.UnionWith(pending);
                    pending.Clear();
                }
                if (x.Op.FlowControl is FlowControl.Return)
                    pending.Clear();
            }
        }
        // Game enums (ConditionFlag) are checked through the tables that pick which values are named.
        return found.Where(t => t.Assembly == Plugin);
    }

    /// <summary>The game conditions GameState names in its block reasons.</summary>
    private static IEnumerable<(string Enum, string Value)> GameStateFlags()
        => typeof(GameState).GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType.IsArray && f.FieldType.GetElementType()!.IsEnum)
            .SelectMany(f => ((Array)f.GetValue(null)!).Cast<object>().Select(v => (f.FieldType.GetElementType()!.Name, v.ToString()!)));

    private static IEnumerable<string> Literals()
    {
        foreach (var m in IlMethod.AllMethods(Plugin).Where(m => !Testing(m.DeclaringType)))
        {
            var il = new IlMethod(m);
            foreach (var x in il.Instructions)
                if (il.String(x) is { Length: > 1 and < 300 } s && char.IsUpper(s[0]) && s.TrimEnd().EndsWith('.'))
                    yield return s; // reasons are sentences

        }
    }

    private static IEnumerable<string> Restatements(string state)
    {
        var p = LogText.Readable(state);
        var cap = p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..];
        return new[] { state, state + ".", p, cap, cap + ".", p.ToUpperInvariant(), p.ToUpperInvariant() + "." };
    }

    private static IEnumerable<string> PlaceNames()
    {
        var raw = new List<string>();
        foreach (var c in MarketCities.All)
        {
            raw.Add(c.Display);
            raw.Add(c.Key);
            raw.AddRange(c.Aliases.Select(Title));
            if (c.RouteKind == CityRouteKind.AethernetHop)
                raw.Add(c.LifestreamArg);
            else if (c.LifestreamArg.StartsWith("tp ", StringComparison.Ordinal))
                raw.Add(c.LifestreamArg[3..]);
        }
        raw.AddRange(PlaceTables.Districts.Values.Select(Title));
        foreach (var r in raw.Distinct().ToList())
        {
            yield return r;
            if (!r.StartsWith("the ", StringComparison.OrdinalIgnoreCase))
                yield return "The " + r;
        }
    }

    private static string Title(string s) => string.Join(' ', s.Split(' ').Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]));

    private static IEnumerable<string> Composed(string name, EstimatorTimings timings)
    {
        yield return MarketBuyRunner.BoardName(name);
        foreach (var here in new[] { true, false })
        foreach (var more in new[] { true, false })
        {
            var opt = new BoardOption("x", name, 99, 500, 501, false, 1234);
            var choice = BoardChooser.Choose(new[] { opt }, here ? 500u : 1u, more, 2000, timings);
            if (choice is not null)
                yield return choice.Reason;
        }
    }

    /// <summary>Every way-back label for every housing district.</summary>
    private static IEnumerable<(string District, string Label)> DistrictLabels()
    {
        foreach (var (territory, district) in PlaceTables.Districts)
        foreach (var kind in Enum.GetValues<StartKind>())
        {
            var a = new StartAnchor
            {
                Kind = kind, District = district, DistrictTerritoryId = territory, TerritoryId = territory, WorldName = "Gilgamesh",
                ZoneName = "Zone", Ward = 3, Plot = kind is StartKind.HousingOutside ? 0 : 12, NearestPlot = 7, Room = 4,
            };
            foreach (var o in ReturnPlanner.Plan(a, Array.Empty<AetherSpot>(), null, 0, Vector3.Zero, new ReturnSettings { WalkYalms = 100 }))
                yield return (district, o.Label);
        }
    }

    /// <summary>Methods where a literal ending in "the " is directly followed by a formatted string.</summary>
    private static IEnumerable<(string Owner, string Literal)> ArticleSites()
    {
        foreach (var m in IlMethod.AllMethods(Plugin).Where(m => !Testing(m.DeclaringType)))
        {
            var il = new IlMethod(m);
            var ins = il.Instructions;
            for (var i = 0; i < ins.Count; i++)
            {
                if (il.String(ins[i]) is not { } s || !Regex.IsMatch(s, @"\bthe $", RegexOptions.IgnoreCase))
                    continue;
                // The next text appended after the literal.
                var appends = 0;
                for (var j = i + 1; j < ins.Count && j < i + 12; j++)
                {
                    if (il.Callee(ins[j]) is not MethodInfo c)
                        continue;
                    if (c.Name == "AppendLiteral" || c.Name.StartsWith("AppendFormatted", StringComparison.Ordinal))
                    {
                        if (appends++ == 0 && c.Name == "AppendLiteral")
                            continue;
                        var valueType = c.IsGenericMethod ? c.GetGenericArguments()[0] : c.GetParameters().FirstOrDefault()?.ParameterType;
                        if (c.Name.StartsWith("AppendFormatted", StringComparison.Ordinal) && valueType == typeof(string))
                            yield return (IlMethod.Owner(m), s);
                        break;
                    }
                    if (c.DeclaringType == typeof(string) && c.Name == "Concat")
                    {
                        yield return (IlMethod.Owner(m), s);
                        break;
                    }
                }
            }
        }
    }

    // ---- helpers ------------------------------------------------------------------

    /// <summary>The in-game self-tests: their notes compare expected and actual values for the developer.</summary>
    private static bool Testing(Type? t) => Testing(t?.Namespace);

    private static bool Testing(string? ns) => ns?.StartsWith("Emptor.Testing", StringComparison.Ordinal) == true;

    private static Type? Resolve(IlMethod il, int token)
    {
        try
        {
            return il.Method.Module.ResolveType(token,
                il.Method.DeclaringType?.IsGenericType == true ? il.Method.DeclaringType.GetGenericArguments() : null,
                il.Method.IsGenericMethod ? il.Method.GetGenericArguments() : null);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Back-to-back repeats of a word, case-insensitive, punctuation between them ignored.</summary>
    private static int Doubles(string s)
    {
        var words = Word.Matches(s).Select(m => m.Value.ToLowerInvariant()).ToList();
        var n = 0;
        for (var i = 1; i < words.Count; i++)
            if (words[i] == words[i - 1])
                n++;
        return n;
    }

    /// <summary>
    /// 1 when "State - reason" repeats one word across the dash and the state is more than that word
    /// ("No listings - Listings never loaded."); a whole state said again is caught as an echo.
    /// </summary>
    private static int Seam(string line, string reason)
    {
        if (line == reason || !line.EndsWith(" - " + reason, StringComparison.Ordinal))
            return 0;
        var state = Word.Matches(line[..^(reason.Length + 3)]).Select(m => m.Value.ToLowerInvariant()).ToList();
        var first = Word.Match(reason) is { Success: true } f ? f.Value.ToLowerInvariant() : null;
        return state.Count > 1 && state[^1] == first ? 1 : 0;
    }

    private static int Count(string s, string phrase)
    {
        if (phrase.Length == 0)
            return 0;
        var n = 0;
        for (var i = s.IndexOf(phrase, StringComparison.OrdinalIgnoreCase); i >= 0; i = s.IndexOf(phrase, i + phrase.Length, StringComparison.OrdinalIgnoreCase))
            n++;
        return n;
    }

    private static string Squash(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
