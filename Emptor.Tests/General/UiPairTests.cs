using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>
/// ImGui's Begin/End and Push/Pop calls must balance on every path through every method: an unbalanced frame makes
/// ImGui assert and Dalamud reports the plugin as "creating errors". Walks each method's IL over all branch paths;
/// a branch on a local is correlated with later branches on the same unchanged local, a branch on anything else (a
/// field or property that can change mid-frame) is not.
/// </summary>
internal static class UiPairTests
{
    private enum Push
    {
        Always,
        WhenTrue,
    }

    private static readonly Dictionary<string, (string Kind, Push How)> Opens = new()
    {
        ["Begin"] = ("Window", Push.Always),
        ["BeginDisabled"] = ("Disabled", Push.Always),
        ["PushID"] = ("ID", Push.Always),
        ["PushStyleColor"] = ("StyleColor", Push.Always),
        ["PushStyleVar"] = ("StyleVar", Push.Always),
        ["PushTextWrapPos"] = ("TextWrapPos", Push.Always),
        ["PushItemWidth"] = ("ItemWidth", Push.Always),
        ["PushFont"] = ("Font", Push.Always),
        ["PushClipRect"] = ("ClipRect", Push.Always),
        ["PushTabStop"] = ("TabStop", Push.Always),
        ["PushButtonRepeat"] = ("ButtonRepeat", Push.Always),
        ["BeginGroup"] = ("Group", Push.Always),
        ["BeginChild"] = ("Child", Push.Always),
        ["BeginTooltip"] = ("Tooltip", Push.Always),
        ["BeginTable"] = ("Table", Push.WhenTrue),
        ["BeginTabBar"] = ("TabBar", Push.WhenTrue),
        ["BeginTabItem"] = ("TabItem", Push.WhenTrue),
        ["BeginCombo"] = ("Combo", Push.WhenTrue),
        ["BeginListBox"] = ("ListBox", Push.WhenTrue),
        ["BeginMenu"] = ("Menu", Push.WhenTrue),
        ["BeginMenuBar"] = ("MenuBar", Push.WhenTrue),
        ["BeginMainMenuBar"] = ("MainMenuBar", Push.WhenTrue),
        ["BeginPopup"] = ("Popup", Push.WhenTrue),
        ["BeginPopupModal"] = ("Popup", Push.WhenTrue),
        ["BeginPopupContextItem"] = ("Popup", Push.WhenTrue),
        ["BeginPopupContextWindow"] = ("Popup", Push.WhenTrue),
        ["BeginPopupContextVoid"] = ("Popup", Push.WhenTrue),
        ["TreeNode"] = ("Tree", Push.WhenTrue),
        ["TreeNodeEx"] = ("Tree", Push.WhenTrue),
    };

    private static readonly Dictionary<string, string> Closes = new()
    {
        ["End"] = "Window",
        ["EndDisabled"] = "Disabled",
        ["PopID"] = "ID",
        ["PopStyleColor"] = "StyleColor",
        ["PopStyleVar"] = "StyleVar",
        ["PopTextWrapPos"] = "TextWrapPos",
        ["PopItemWidth"] = "ItemWidth",
        ["PopFont"] = "Font",
        ["PopClipRect"] = "ClipRect",
        ["PopTabStop"] = "TabStop",
        ["PopButtonRepeat"] = "ButtonRepeat",
        ["EndGroup"] = "Group",
        ["EndChild"] = "Child",
        ["EndTooltip"] = "Tooltip",
        ["EndTable"] = "Table",
        ["EndTabBar"] = "TabBar",
        ["EndTabItem"] = "TabItem",
        ["EndCombo"] = "Combo",
        ["EndListBox"] = "ListBox",
        ["EndMenu"] = "Menu",
        ["EndMenuBar"] = "MenuBar",
        ["EndMainMenuBar"] = "MainMenuBar",
        ["EndPopup"] = "Popup",
        ["TreePop"] = "Tree",
    };

    private static readonly string[] Kinds = Opens.Values.Select(v => v.Kind).Concat(Closes.Values).Distinct().OrderBy(k => k).ToArray();

    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("UI", "ImGui Begin/End and Push/Pop balance on every path", ctx =>
        {
            var problems = new List<string>();
            var checkedMethods = 0;
            foreach (var m in IlMethod.AllMethods(typeof(Plugin).Assembly))
            {
                var il = new IlMethod(m);
                if (!il.Instructions.Any(i => PairCall(il, i) is not null))
                    continue;
                checkedMethods++;
                problems.AddRange(Analyze(il).Select(p => $"{IlMethod.Owner(m)}: {p}"));
            }
            ctx.Note($"{checkedMethods} methods with ImGui pairs walked");
            ctx.Check(checkedMethods > 0, "no method calls an ImGui Begin/Push: the scan found nothing to check");
            ctx.Check(problems.Count == 0, "unbalanced ImGui pairs:\n  " + string.Join("\n  ", problems.Distinct().Take(20)));
        }, "Every method's ImGui Begin/End, Push/Pop and TreeNode/TreePop calls balance on every branch path; a pair guarded twice by a field or property read fails.");
    }

    private static string? PairCall(IlMethod il, IlInstruction ins)
    {
        var callee = il.Callee(ins);
        if (callee is null || callee.DeclaringType?.Name != "ImGui" || callee.DeclaringType.Namespace?.StartsWith("Dalamud.Bindings.ImGui", StringComparison.Ordinal) != true)
            return null;
        return Opens.ContainsKey(callee.Name) || Closes.ContainsKey(callee.Name) ? callee.Name : null;
    }

    private readonly record struct Val(char Tag, long N)
    {
        public static readonly Val Unknown = new('?', 0);
        public static Val Local(long i) => new('L', i);
        public static Val Const(long n) => new('C', n);

        public long? FactKey => Tag switch { 'L' => N, 'S' => SymBase + N, _ => null };
    }

    private const long SymBase = 1_000_000_000;

    private static Val Fresh(State s, IlInstruction ins)
    {
        s.Facts.Remove(SymBase + ins.Offset);
        return new Val('S', ins.Offset);
    }

    private sealed class State
    {
        public int Offset;
        public int[] Depth = new int[Kinds.Length];
        public Dictionary<long, long> Facts = new();
        public List<Val> Stack = new();
        public List<string> Trail = new();

        public State Clone(int offset) => new()
        {
            Offset = offset,
            Depth = (int[])Depth.Clone(),
            Facts = new Dictionary<long, long>(Facts),
            Stack = new List<Val>(Stack),
            Trail = new List<string>(Trail),
        };

        public string Key()
        {
            var sb = new StringBuilder();
            sb.Append(Offset).Append('|').Append(string.Join(",", Depth)).Append('|');
            foreach (var kv in Facts.OrderBy(k => k.Key))
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
            sb.Append('|');
            foreach (var v in Stack)
                sb.Append(v.Tag).Append(v.N).Append(',');
            return sb.ToString();
        }
    }

    private static List<string> Analyze(IlMethod il)
    {
        var problems = new List<string>();
        var seen = new HashSet<string>();
        var work = new Stack<State>();
        var returns = il.Method is MethodInfo mi && mi.ReturnType != typeof(void);
        var tryStarts = il.Body.ExceptionHandlingClauses
            .Where(c => c.Flags is ExceptionHandlingClauseOptions.Clause or ExceptionHandlingClauseOptions.Filter or ExceptionHandlingClauseOptions.Finally or ExceptionHandlingClauseOptions.Fault)
            .ToLookup(c => c.TryOffset);
        // Only locals and arguments loaded straight into a branch can correlate two branches.
        var relevant = new HashSet<long>();
        for (var i = 0; i + 1 < il.Instructions.Count; i++)
        {
            var next = il.Instructions[i + 1].Op;
            if ((LocalIndex(il.Instructions[i]) ?? ArgKey(il.Instructions[i])) is { } key && IsLoad(il.Instructions[i].Op)
                && (next == OpCodes.Brtrue || next == OpCodes.Brtrue_S || next == OpCodes.Brfalse || next == OpCodes.Brfalse_S))
                relevant.Add(key);
        }
        work.Push(new State());
        var steps = 0;

        while (work.Count > 0)
        {
            var s = work.Pop();
            while (true)
            {
                if (++steps > 400_000)
                {
                    problems.Add("too many paths to walk; simplify the method or extend the walker");
                    return problems;
                }
                Prune(s, relevant);
                if (!seen.Add(s.Key()))
                    break;
                foreach (var c in tryStarts[s.Offset])
                {
                    var h = s.Clone(c.Flags == ExceptionHandlingClauseOptions.Filter ? c.FilterOffset : c.HandlerOffset);
                    h.Stack.Clear();
                    if (c.Flags is not (ExceptionHandlingClauseOptions.Finally or ExceptionHandlingClauseOptions.Fault))
                        h.Stack.Add(Val.Unknown);
                    work.Push(h);
                }
                if (!il.IndexAt.TryGetValue(s.Offset, out var index))
                    break;
                var ins = il.Instructions[index];
                var op = ins.Op;

                // ---- ImGui pairs ----
                var name = PairCall(il, ins);
                if (name is not null)
                {
                    var callee = il.Callee(ins)!;
                    var args = callee.GetParameters().Length;
                    var argVals = Take(s, args);
                    if (argVals is null)
                        return Lost(problems, ins);
                    var line = $"{name}@IL_{ins.Offset:X4}";
                    if (Opens.TryGetValue(name, out var open))
                    {
                        var k = Array.IndexOf(Kinds, open.Kind);
                        var hasResult = callee is MethodInfo cm && cm.ReturnType != typeof(void);
                        if (open.How == Push.WhenTrue && hasResult)
                        {
                            var taken = s.Clone(ins.Next);
                            taken.Depth[k]++;
                            taken.Stack.Add(Val.Const(1));
                            taken.Trail.Add(line + "=true");
                            work.Push(taken);
                            s.Stack.Add(Val.Const(0));
                            s.Trail.Add(line + "=false");
                            s.Offset = ins.Next;
                            continue;
                        }
                        s.Depth[k]++;
                        if (hasResult)
                            s.Stack.Add(Fresh(s, ins));
                    }
                    else
                    {
                        var k = Array.IndexOf(Kinds, Closes[name]);
                        var count = 1L;
                        if (name is "PopStyleColor" or "PopStyleVar" && args == 1)
                        {
                            if (argVals[0].Tag != 'C')
                            {
                                problems.Add($"{name} with a count that isn't a constant (IL_{ins.Offset:X4})");
                                break;
                            }
                            count = argVals[0].N;
                        }
                        s.Depth[k] -= (int)count;
                        if (s.Depth[k] < 0)
                        {
                            problems.Add($"{name} without a matching open on path {Path(s, line)}");
                            break;
                        }
                        if (callee is MethodInfo cm && cm.ReturnType != typeof(void))
                            s.Stack.Add(Fresh(s, ins));
                    }
                    s.Trail.Add(line);
                    if (s.Depth.Any(d => d > 32))
                    {
                        problems.Add($"opens pile up in a loop on path {Path(s, line)}");
                        break;
                    }
                    s.Offset = ins.Next;
                    continue;
                }

                // ---- control flow ----
                if (op == OpCodes.Ret)
                {
                    var open = Kinds.Where((_, i) => s.Depth[i] != 0).Select(k => $"{k} x{s.Depth[Array.IndexOf(Kinds, k)]}").ToList();
                    if (open.Count > 0)
                        problems.Add($"returns with {string.Join(", ", open)} still open on path {Path(s, "ret")}");
                    break;
                }
                if (op == OpCodes.Throw || op == OpCodes.Rethrow || op == OpCodes.Endfinally || op == OpCodes.Endfilter)
                    break;
                if (op == OpCodes.Leave || op == OpCodes.Leave_S)
                {
                    s.Stack.Clear();
                    s.Offset = ins.Targets[0];
                    continue;
                }
                if (op == OpCodes.Br || op == OpCodes.Br_S)
                {
                    s.Offset = ins.Targets[0];
                    continue;
                }
                if (op == OpCodes.Brtrue || op == OpCodes.Brtrue_S || op == OpCodes.Brfalse || op == OpCodes.Brfalse_S)
                {
                    var v = Take(s, 1);
                    if (v is null)
                        return Lost(problems, ins);
                    var jumpIfTrue = op == OpCodes.Brtrue || op == OpCodes.Brtrue_S;
                    long? known = v[0].Tag == 'C' ? v[0].N : v[0].FactKey is { } fk && s.Facts.TryGetValue(fk, out var f) ? f : null;
                    if (known is { } kv)
                    {
                        s.Offset = (kv != 0) == jumpIfTrue ? ins.Targets[0] : ins.Next;
                        continue;
                    }
                    var other = s.Clone(ins.Targets[0]);
                    s.Offset = ins.Next;
                    if (v[0].FactKey is { } key)
                    {
                        other.Facts[key] = jumpIfTrue ? 1 : 0;
                        s.Facts[key] = jumpIfTrue ? 0 : 1;
                    }
                    work.Push(other);
                    continue;
                }
                if (op == OpCodes.Switch)
                {
                    if (Take(s, 1) is null)
                        return Lost(problems, ins);
                    foreach (var t in ins.Targets)
                        work.Push(s.Clone(t));
                    s.Offset = ins.Next;
                    continue;
                }
                if (op.FlowControl == FlowControl.Cond_Branch)
                {
                    if (Take(s, 2) is null)
                        return Lost(problems, ins);
                    work.Push(s.Clone(ins.Targets[0]));
                    s.Offset = ins.Next;
                    continue;
                }

                // ---- values we track (arguments share the fact table under negative keys) ----
                var local = LocalIndex(ins) ?? ArgKey(ins);
                if (local is { } li && IsLoad(op))
                {
                    s.Stack.Add(Val.Local(li));
                }
                else if (local is { } si && IsStore(op))
                {
                    var v = Take(s, 1);
                    if (v is null)
                        return Lost(problems, ins);
                    s.Facts.Remove(si);
                    if (v[0].Tag == 'C')
                        s.Facts[si] = v[0].N;
                    else if (v[0].FactKey is { } ck && s.Facts.TryGetValue(ck, out var copied))
                        s.Facts[si] = copied;
                }
                else if (local is { } ai)
                {
                    s.Facts.Remove(ai);
                    s.Stack.Add(Fresh(s, ins));
                }
                else if (Const(ins) is { } c)
                {
                    s.Stack.Add(Val.Const(c));
                }
                else if (op == OpCodes.Dup)
                {
                    if (s.Stack.Count == 0)
                        return Lost(problems, ins);
                    s.Stack.Add(s.Stack[^1]);
                }
                else if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
                {
                    var callee = il.Callee(ins);
                    if (callee is null)
                        return Lost(problems, ins);
                    var pops = callee.GetParameters().Length + (op != OpCodes.Newobj && !callee.IsStatic ? 1 : 0);
                    if (Take(s, pops) is null)
                        return Lost(problems, ins);
                    if (op == OpCodes.Newobj || (callee is MethodInfo rm && rm.ReturnType != typeof(void)))
                        s.Stack.Add(Fresh(s, ins));
                }
                else if (op == OpCodes.Calli || op == OpCodes.Jmp)
                {
                    return Lost(problems, ins);
                }
                else
                {
                    if (Take(s, Pops(op.StackBehaviourPop)) is null)
                        return Lost(problems, ins);
                    for (var i = 0; i < Pushes(op.StackBehaviourPush); i++)
                        s.Stack.Add(Fresh(s, ins));
                }
                s.Offset = ins.Next;
            }
        }
        _ = returns;
        return problems;
    }

    private static void Prune(State s, HashSet<long> relevant)
    {
        if (s.Facts.Count == 0)
            return;
        var onStack = s.Stack.Select(v => v.FactKey).Where(k => k is not null).Select(k => k!.Value).ToHashSet();
        foreach (var k in s.Facts.Keys.ToList())
        {
            if (k >= SymBase ? !onStack.Contains(k) : !relevant.Contains(k))
                s.Facts.Remove(k);
        }
    }

    private static List<string> Lost(List<string> problems, IlInstruction ins)
    {
        problems.Add($"the walker lost track of the stack at IL_{ins.Offset:X4} ({ins.Op.Name}); extend it");
        return problems;
    }

    private static string Path(State s, string last)
        => string.Join(" > ", s.Trail.TakeLast(12).Append(last));

    private static Val[]? Take(State s, int n)
    {
        if (s.Stack.Count < n)
            return null;
        var vals = s.Stack.GetRange(s.Stack.Count - n, n).ToArray();
        s.Stack.RemoveRange(s.Stack.Count - n, n);
        return vals;
    }

    private static bool IsLoad(OpCode op)
        => op == OpCodes.Ldarg || op == OpCodes.Ldarg_S || op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3
           || op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3;

    private static bool IsStore(OpCode op)
        => op == OpCodes.Starg || op == OpCodes.Starg_S || op == OpCodes.Stloc || op == OpCodes.Stloc_S || op == OpCodes.Stloc_0 || op == OpCodes.Stloc_1 || op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3;

    private static long? LocalIndex(IlInstruction ins)
    {
        var op = ins.Op;
        if (op == OpCodes.Ldloc_0 || op == OpCodes.Stloc_0)
            return 0;
        if (op == OpCodes.Ldloc_1 || op == OpCodes.Stloc_1)
            return 1;
        if (op == OpCodes.Ldloc_2 || op == OpCodes.Stloc_2)
            return 2;
        if (op == OpCodes.Ldloc_3 || op == OpCodes.Stloc_3)
            return 3;
        if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Stloc || op == OpCodes.Stloc_S
            || op == OpCodes.Ldloca || op == OpCodes.Ldloca_S)
            return ins.Operand;
        return null;
    }

    private static long? ArgKey(IlInstruction ins)
    {
        var op = ins.Op;
        long? i = op == OpCodes.Ldarg_0 ? 0 : op == OpCodes.Ldarg_1 ? 1 : op == OpCodes.Ldarg_2 ? 2 : op == OpCodes.Ldarg_3 ? 3
            : op == OpCodes.Ldarg || op == OpCodes.Ldarg_S || op == OpCodes.Starg || op == OpCodes.Starg_S
              || op == OpCodes.Ldarga || op == OpCodes.Ldarga_S ? ins.Operand : null;
        return i is { } n ? -(n + 1) : null;
    }

    private static long? Const(IlInstruction ins)
    {
        var op = ins.Op;
        if (op == OpCodes.Ldc_I4_M1)
            return -1;
        if (op.Value >= OpCodes.Ldc_I4_0.Value && op.Value <= OpCodes.Ldc_I4_8.Value)
            return op.Value - OpCodes.Ldc_I4_0.Value;
        if (op == OpCodes.Ldc_I4_S || op == OpCodes.Ldc_I4)
            return ins.Operand;
        return null;
    }

    private static int Pops(StackBehaviour b) => b switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8
            or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8
            or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref
            or StackBehaviour.Popref_popi_pop1 => 3,
        _ => 0,
    };

    private static int Pushes(StackBehaviour b) => b switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4
            or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        _ => 0,
    };
}
