using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>
/// Structural rules over every method in Emptor.dll (IL), each the general form of a bug we shipped or nearly shipped.
/// </summary>
internal static class ArchitectureRules
{
    private sealed record Banned(Func<MethodBase, bool> Match, string Why);

    private static readonly Banned[] BannedCalls =
    {
        new(m => m.DeclaringType?.Name == "ClickHelperExtensions" && m.Name.StartsWith("ClickAddonButton", StringComparison.Ordinal),
            "sends the game a click with a null AtkEvent (crashed AddonItemSearch.ReceiveEvent three times)"),
        new(m => m.Name == "Show" && m.DeclaringType?.Namespace?.StartsWith("FFXIVClientStructs", StringComparison.Ordinal) == true
                 && m.DeclaringType.Name.StartsWith("Agent", StringComparison.Ordinal),
            "opens a game window cold, without interacting with the object it belongs to (the market board auto-run)"),
        new(m => m.Name.StartsWith("FindWindow", StringComparison.Ordinal) || m.Name.StartsWith("EnumWindows", StringComparison.Ordinal)
                 || (m.DeclaringType == typeof(System.Diagnostics.Process) && m.Name is "GetProcessesByName" or "get_MainWindowHandle"),
            "finds a window process-wide: with two game clients it picks the wrong one; use Dalamud's own window handle"),
        new(m => m.DeclaringType is { } t && typeof(Assembly).IsAssignableFrom(t) && m.Name is "get_Location" or "get_CodeBase" or "get_EscapedCodeBase",
            "Dalamud loads plugins from memory: the assembly has no file (\"built unknown\")"),
        new(m => m.DeclaringType is { } t && typeof(Module).IsAssignableFrom(t) && m.Name == "get_FullyQualifiedName",
            "Dalamud loads plugins from memory: the module has no file"),
    };

    // Commands that start a teleport or world/data-centre travel. The game refuses them while the character is
    // occupied (a board window still closing after an order), so each must sit behind a teleport-block check.
    private static readonly string[] TravelDispatch =
    {
        "Lifestream.RunLiCommand", "Lifestream.GoToMarketBoard", "Lifestream.Teleport", "Lifestream.ChangeWorld",
        "PlayerActions.Return",
    };

    private const string Gate = "GameState.GetTeleportBlock";

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Architecture", "No banned native or process-wide calls", ctx =>
        {
            var hits = new List<string>();
            foreach (var m in IlMethod.AllMethods(typeof(Plugin).Assembly))
            {
                var il = new IlMethod(m);
                foreach (var ins in il.Instructions)
                {
                    var callee = il.Callee(ins);
                    if (callee is null)
                        continue;
                    foreach (var b in BannedCalls.Where(b => b.Match(callee)))
                        hits.Add($"{IlMethod.Owner(m)} calls {callee.DeclaringType?.Name}.{callee.Name}: {b.Why}");
                }
            }
            foreach (var t in typeof(Plugin).Assembly.GetTypes())
            {
                foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.GetCustomAttribute<DllImportAttribute>() is null && m.GetCustomAttribute<LibraryImportAttribute>() is null)
                        continue;
                    foreach (var b in BannedCalls.Where(b => b.Match(m)))
                        hits.Add($"{t.Name} imports {m.Name}: {b.Why}");
                }
            }
            ctx.Check(hits.Count == 0, "banned calls:\n  " + string.Join("\n  ", hits.Distinct()));
        }, "Every method in Emptor.dll, IL scan: no synthetic addon clicks, cold-opened agents, process-wide window lookups or assembly file paths.");

        yield return GeneralTests.T("Architecture", "Every teleport and world travel waits until the character is free", ctx =>
        {
            var asm = typeof(Plugin).Assembly;
            var methods = IlMethod.AllMethods(asm).Select(m => new IlMethod(m)).ToList();
            var gates = GateMethods(methods);
            var problems = new List<string>();
            var sites = 0;
            foreach (var il in methods)
            {
                var owner = il.Method.DeclaringType?.Name;
                if (owner is "Lifestream" or "PlayerActions")
                    continue;
                var dispatches = il.Instructions.Where(i => il.Callee(i) is { } c && TravelDispatch.Contains($"{c.DeclaringType?.Name}.{c.Name}")).ToList();
                if (dispatches.Count == 0)
                    continue;
                // Lambdas and async methods are split across compiler-generated methods and resume points, so
                // there the source method (all its pieces) must consult the gate; elsewhere the gate must dominate.
                if (SourceMethod(il.Method) is { } source)
                {
                    sites += dispatches.Count;
                    var family = methods.Where(f => SourceMethod(f.Method) == source && f.Method.DeclaringType?.Assembly == asm
                                                    && (f.Method.DeclaringType == il.Method.DeclaringType || f.Method.DeclaringType?.DeclaringType == il.Method.DeclaringType?.DeclaringType
                                                        || f.Method.DeclaringType == il.Method.DeclaringType?.DeclaringType || f.Method.DeclaringType?.DeclaringType == il.Method.DeclaringType));
                    if (!family.Any(f => f.Instructions.Any(i => f.Callee(i) is { } c && gates.Contains(c))))
                        problems.Add($"{IlMethod.Owner(il.Method)} calls {il.Callee(dispatches[0])!.Name}, and {source} never checks {Gate}");
                    continue;
                }
                var gated = MustPass(il, i => il.Callee(i) is { } c && gates.Contains(c));
                foreach (var d in dispatches)
                {
                    sites++;
                    if (!gated[il.IndexAt[d.Offset]])
                        problems.Add($"{IlMethod.Owner(il.Method)} calls {il.Callee(d)!.Name} at IL_{d.Offset:X4} on a path that never checked {Gate}");
                }
            }
            ctx.Note($"{sites} travel dispatch sites, {gates.Count} gate method(s)");
            ctx.Check(sites > 0, "found no travel dispatch: the rule's method list is stale");
            ctx.Check(problems.Count == 0, "travel sent without waiting until the character is free:\n  " + string.Join("\n  ", problems));
        }, "Every call that starts a teleport or world travel is reached only through a check of GameState.GetTeleportBlock (directly or via a helper).");

        yield return GeneralTests.T("Architecture", "Every keystroke sent to the game first takes the keys back from Dalamud's text boxes", ctx =>
        {
            var methods = IlMethod.AllMethods(typeof(Plugin).Assembly).Select(m => new IlMethod(m)).ToList();
            var releases = methods.Where(ClearsWantTextInput).Select(m => m.Method).ToHashSet();
            var problems = new List<string>();
            var sites = 0;
            foreach (var il in methods)
            {
                var sends = il.Instructions.Where(i => il.Callee(i) is { } c && SendsKeys(c)).ToList();
                if (sends.Count == 0)
                    continue;
                var released = MustPass(il, i => il.Callee(i) is { } c && releases.Contains(c));
                foreach (var s in sends)
                {
                    sites++;
                    if (!released[il.IndexAt[s.Offset]])
                        problems.Add($"{IlMethod.Owner(il.Method)} calls {il.Callee(s)!.Name} at IL_{s.Offset:X4}");
                }
            }
            ctx.Note($"{sites} key-sending sites, {releases.Count} release method(s)");
            ctx.Check(sites > 0, "found no key-sending call: the rule's import list is stale");
            ctx.Check(problems.Count == 0, "keys sent while a focused Dalamud text box could take them:\n  " + string.Join("\n  ", problems));
        }, "Every call to a Windows import that sends keys is reached only after a call that clears ImGui's WantTextInput, which Dalamud uses to claim key messages.");
    }

    private static readonly string[] KeyImports = { "SendMessage", "PostMessage", "SendNotifyMessage", "SendInput", "keybd_event" };

    private static bool SendsKeys(MethodBase m)
        => m.GetCustomAttribute<DllImportAttribute>() is { } import
           && KeyImports.Any(k => (import.EntryPoint ?? m.Name).StartsWith(k, StringComparison.Ordinal) || m.Name.StartsWith(k, StringComparison.Ordinal));

    /// <summary>Whether the method stores false through ImGuiIO.WantTextInput (a ref-returning property).</summary>
    private static bool ClearsWantTextInput(IlMethod il)
    {
        for (var i = 0; i + 2 < il.Instructions.Count; i++)
        {
            if (il.Callee(il.Instructions[i])?.Name == "get_WantTextInput"
                && il.Instructions[i + 1].Op == OpCodes.Ldc_I4_0 && il.Instructions[i + 2].Op == OpCodes.Stind_I1)
                return true;
        }
        return false;
    }

    /// <summary>The gate itself and every Emptor method that consults it (a "can I travel now?" helper).</summary>
    private static HashSet<MethodBase> GateMethods(List<IlMethod> methods)
    {
        var gates = new HashSet<MethodBase>();
        var gate = methods.Select(m => m.Method).FirstOrDefault(m => $"{m.DeclaringType?.Name}.{m.Name}" == Gate);
        if (gate is null)
            return gates;
        gates.Add(gate);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var il in methods)
            {
                if (gates.Contains(il.Method) || il.Method.DeclaringType?.Name is "Lifestream" or "PlayerActions")
                    continue;
                if (il.Instructions.Any(i => il.Callee(i) is { } c && gates.Contains(c)))
                    grew = gates.Add(il.Method) || grew;
            }
        }
        return gates;
    }

    /// <summary>
    /// "TeleportTo" for a lambda "&lt;TeleportTo&gt;b__4" or an async state machine "&lt;TeleportTo&gt;d__7.MoveNext";
    /// null for a method the compiler didn't generate.
    /// </summary>
    private static string? SourceMethod(MethodBase m)
    {
        foreach (var name in new[] { m.Name, m.DeclaringType?.Name ?? string.Empty })
        {
            var open = name.IndexOf('<');
            var close = name.IndexOf('>');
            if (open >= 0 && close > open + 1)
                return name[(open + 1)..close];
        }
        return null;
    }

    /// <summary>For each instruction: whether every path from the method's entry passed an instruction matching <paramref name="mark"/> before reaching it.</summary>
    private static bool[] MustPass(IlMethod il, Func<IlInstruction, bool> mark)
    {
        var n = il.Instructions.Count;
        var into = new bool?[n];
        var preds = new List<int>[n];
        for (var i = 0; i < n; i++)
            preds[i] = new List<int>();
        for (var i = 0; i < n; i++)
        {
            foreach (var s in Successors(il, i))
                preds[s].Add(i);
        }
        var entries = new HashSet<int> { 0 };
        foreach (var c in il.Body.ExceptionHandlingClauses)
        {
            if (il.IndexAt.TryGetValue(c.HandlerOffset, out var h))
                entries.Add(h);
            if (c.Flags == ExceptionHandlingClauseOptions.Filter && il.IndexAt.TryGetValue(c.FilterOffset, out var f))
                entries.Add(f);
        }
        // Greatest fixed point: start "passed" everywhere except entries, then knock out.
        var outOf = new bool[n];
        for (var i = 0; i < n; i++)
            outOf[i] = true;
        bool In(int i) => !entries.Contains(i) && preds[i].Count > 0 && preds[i].All(p => outOf[p]);
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < n; i++)
            {
                var v = In(i) || mark(il.Instructions[i]);
                if (v != outOf[i])
                {
                    outOf[i] = v;
                    changed = true;
                }
            }
        }
        var result = new bool[n];
        for (var i = 0; i < n; i++)
            result[i] = In(i);
        _ = into;
        return result;
    }

    private static IEnumerable<int> Successors(IlInstruction ins, IlMethod il)
    {
        var op = ins.Op;
        foreach (var t in ins.Targets)
        {
            if (il.IndexAt.TryGetValue(t, out var ti))
                yield return ti;
        }
        var ends = op == OpCodes.Ret || op == OpCodes.Throw || op == OpCodes.Rethrow || op == OpCodes.Br || op == OpCodes.Br_S
                   || op == OpCodes.Leave || op == OpCodes.Leave_S || op == OpCodes.Endfinally || op == OpCodes.Endfilter || op == OpCodes.Jmp;
        if (!ends && il.IndexAt.TryGetValue(ins.Next, out var ni))
            yield return ni;
    }

    private static IEnumerable<int> Successors(IlMethod il, int i) => Successors(il.Instructions[i], il);
}
