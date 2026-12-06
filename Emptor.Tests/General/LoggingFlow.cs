using System.Reflection;
using System.Reflection.Emit;

namespace Emptor.Tests.General;

/// <summary>
/// Where text values flow in the plugin's IL: a small taint analysis (per-method stack simulation,
/// flow-insensitive locals and fields, call summaries to a fixed point) that finds full file paths and raw
/// enum names reaching user-visible text (the plugin log, its log delegates, chat, notifications, the
/// free-text members of IPC replies, and for paths also ImGui text).
/// </summary>
internal sealed class LoggingFlow
{
    public const long PathBit = 1, EnumBit = 2;
    private const long Concrete = PathBit | EnumBit;
    private const int ParamShift = 2;
    private const int MaxParams = 60;

    public sealed record Violation(string Method, string Namespace, int Offset, string Sink, long Bits, string Near)
    {
        public override string ToString()
            => $"{Method} IL_{Offset:x4}: {((Bits & PathBit) != 0 ? "a full path" : "")}{((Bits & Concrete) == Concrete ? " and " : "")}{((Bits & EnumBit) != 0 ? "a raw enum name" : "")} reaches {Sink}{(Near.Length > 0 ? $" (near \"{Near}\")" : "")}";
    }

    private sealed class Val(long t)
    {
        public long T = t;
        public int AddrLocal = -1;
        public int AddrArg = -1;
        public string? Origin;
    }

    private sealed class Summary
    {
        public long ReturnConst;
        public long ReturnParams;
        public readonly Dictionary<int, long> SinkParams = new();
        public readonly Dictionary<int, HashSet<(Guid, int)>> ParamToFields = new();

        public string Key() => $"{ReturnConst}|{ReturnParams}|{string.Join(",", SinkParams.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"))}|{string.Join(",", ParamToFields.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value.Count}"))}";
    }

    private readonly Assembly plugin;
    private readonly Dictionary<(Guid, int), Summary> summaries = new();
    private readonly Dictionary<(Guid, int), long> fields = new();
    private readonly List<Violation> found = new();
    private bool collect;

    public int Methods { get; private set; }
    public int Skipped { get; private set; }

    private LoggingFlow(Assembly plugin) => this.plugin = plugin;

    public static (List<Violation> Violations, LoggingFlow Flow) Analyze(Assembly plugin)
    {
        var f = new LoggingFlow(plugin);
        var methods = IlMethod.AllMethods(plugin).Select(m => new IlMethod(m)).ToList();
        f.Methods = methods.Count;
        for (var round = 0; round < 25; round++)
        {
            var before = f.State();
            foreach (var m in methods)
                f.Run(m);
            if (f.State() == before)
                break;
        }
        f.collect = true;
        f.Skipped = 0;
        foreach (var m in methods)
            f.Run(m);
        return (f.found.Distinct().ToList(), f);
    }

    private string State()
        => string.Join(";", summaries.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.Key()}"))
           + "#" + string.Join(";", fields.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"));

    private static (Guid, int) Key(MemberInfo m) => (m.Module.ModuleVersionId, m.MetadataToken);

    private Summary SummaryOf(MethodBase m)
    {
        var k = Key(m);
        if (!summaries.TryGetValue(k, out var s))
            summaries[k] = s = new Summary();
        return s;
    }

    /// <summary>The plugin methods whose argument reaches a sink, with the parameter index (this = 0).</summary>
    public IEnumerable<string> SinkMethods()
        => summaries.Where(s => s.Value.SinkParams.Count > 0).Select(s => s.Key.ToString());

    private void Run(IlMethod il)
    {
        var m = il.Method;
        var me = SummaryOf(m);
        var nArgs = (m.IsStatic ? 0 : 1) + m.GetParameters().Length;
        var args = Enumerable.Range(0, nArgs).Select(i => new Val(i < MaxParams ? 1L << (ParamShift + i) : 0)).ToArray();
        var locals = Enumerable.Range(0, il.Body.LocalVariables.Count).Select(_ => new Val(0)).ToArray();
        var handlers = il.Body.ExceptionHandlingClauses
            .SelectMany(c => c.Flags == ExceptionHandlingClauseOptions.Filter ? new[] { c.HandlerOffset, c.FilterOffset } : new[] { c.HandlerOffset })
            .ToHashSet();
        var catchStarts = il.Body.ExceptionHandlingClauses
            .Where(c => c.Flags is ExceptionHandlingClauseOptions.Clause or ExceptionHandlingClauseOptions.Filter)
            .SelectMany(c => c.Flags == ExceptionHandlingClauseOptions.Filter ? new[] { c.HandlerOffset, c.FilterOffset } : new[] { c.HandlerOffset })
            .ToHashSet();
        try
        {
            for (var pass = 0; pass < 3; pass++)
            {
                var before = string.Join(",", locals.Select(l => l.T));
                Pass(il, me, args, locals, handlers, catchStarts);
                if (string.Join(",", locals.Select(l => l.T)) == before)
                    break;
            }
        }
        catch (NotSupportedException)
        {
            Skipped++;
        }
    }

    private void Pass(IlMethod il, Summary me, Val[] args, Val[] locals, HashSet<int> handlers, HashSet<int> catchStarts)
    {
        var stack = new List<Val>();
        var at = new Dictionary<int, List<Val>>();
        Type? constrained = null;
        var ins = il.Instructions;
        for (var i = 0; i < ins.Count; i++)
        {
            var x = ins[i];
            if (handlers.Contains(x.Offset))
                stack = catchStarts.Contains(x.Offset) ? new List<Val> { new(0) } : new List<Val>();
            else if (i > 0 && ins[i - 1].Op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
                stack = at.TryGetValue(x.Offset, out var s) ? Copy(s) : new List<Val>();
            else if (at.TryGetValue(x.Offset, out var s2))
                stack = Merge(stack, s2);

            Val Pop()
            {
                if (stack.Count == 0)
                    return new Val(0);
                var v = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return v;
            }

            var op = x.Op;
            if (op == OpCodes.Constrained)
            {
                constrained = Resolve(il, (int)x.Operand);
                continue;
            }
            var c = constrained;
            constrained = null;

            if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj)
            {
                Call(il, x, me, stack, locals, args, c);
            }
            else if (op == OpCodes.Calli)
            {
                throw new NotSupportedException();
            }
            else if (LdArg(op, x) is { } la)
            {
                stack.Add(la < args.Length ? args[la] : new Val(0));
            }
            else if (StArg(op, x) is { } sa)
            {
                var v = Pop();
                if (sa < args.Length)
                    args[sa].T |= v.T;
            }
            else if (op == OpCodes.Ldarga || op == OpCodes.Ldarga_S)
            {
                var n = (int)x.Operand;
                stack.Add(new Val(n < args.Length ? args[n].T : 0) { AddrArg = n });
            }
            else if (LdLoc(op, x) is { } ll)
            {
                stack.Add(locals[ll]);
            }
            else if (StLoc(op, x) is { } sl)
            {
                locals[sl].T |= Pop().T;
            }
            else if (op == OpCodes.Ldloca || op == OpCodes.Ldloca_S)
            {
                var n = (int)x.Operand;
                stack.Add(new Val(locals[n].T) { AddrLocal = n });
            }
            else if (op == OpCodes.Dup)
            {
                var v = Pop();
                stack.Add(v);
                stack.Add(v);
            }
            else if (op == OpCodes.Ldfld || op == OpCodes.Ldsfld || op == OpCodes.Ldflda || op == OpCodes.Ldsflda)
            {
                if (op == OpCodes.Ldfld || op == OpCodes.Ldflda)
                    Pop();
                var f = il.Field(x);
                stack.Add(new Val(f is null ? 0 : fields.GetValueOrDefault(Key(f))) { Origin = f?.Name });
            }
            else if (op == OpCodes.Stfld || op == OpCodes.Stsfld)
            {
                var v = Pop();
                var obj = op == OpCodes.Stfld ? Pop() : null;
                if (obj is { AddrLocal: >= 0 })
                    locals[obj.AddrLocal].T |= v.T;
                if (il.Field(x) is { } f)
                {
                    StoreField(me, Key(f), v.T);
                    if (ReplyText(f.DeclaringType, PropertyName(f.Name)) is { } sink)
                        Reach(il, x, me, v.T, EnumBit, sink);
                }
            }
            else if (op.Name!.StartsWith("ldelem", StringComparison.Ordinal))
            {
                Pop();
                var arr = Pop();
                stack.Add(new Val(arr.T));
            }
            else if (op.Name.StartsWith("stelem", StringComparison.Ordinal))
            {
                var v = Pop();
                Pop();
                var arr = Pop();
                arr.T |= v.T;
                if (arr.AddrLocal >= 0)
                    locals[arr.AddrLocal].T |= v.T;
            }
            else if (op == OpCodes.Box)
            {
                var v = Pop();
                var t = Resolve(il, (int)x.Operand);
                stack.Add(new Val(v.T | (Compound(t) ? EnumBit : 0)));
            }
            else if (op == OpCodes.Unbox_Any || op == OpCodes.Castclass || op == OpCodes.Isinst || op == OpCodes.Unbox)
            {
                stack.Add(Pop());
            }
            else if (op == OpCodes.Ret)
            {
                if (il.Method is MethodInfo { ReturnType: var rt } && rt != typeof(void))
                {
                    var v = Pop();
                    me.ReturnConst |= v.T & Concrete;
                    me.ReturnParams |= v.T >> ParamShift;
                }
                stack.Clear();
            }
            else if (op == OpCodes.Leave || op == OpCodes.Leave_S)
            {
                stack.Clear();
                foreach (var t in x.Targets)
                    at.TryAdd(t, new List<Val>());
            }
            else
            {
                for (var p = Pops(op.StackBehaviourPop); p > 0; p--)
                    Pop();
                for (var p = Pushes(op.StackBehaviourPush); p > 0; p--)
                    stack.Add(new Val(0));
            }

            if (x.Targets.Length > 0 && op != OpCodes.Leave && op != OpCodes.Leave_S)
                foreach (var t in x.Targets)
                    at[t] = at.TryGetValue(t, out var prev) ? Merge(prev, stack) : Copy(stack);
        }
    }

    private void StoreField(Summary me, (Guid, int) f, long t)
    {
        if ((t & Concrete) != 0)
            fields[f] = fields.GetValueOrDefault(f) | (t & Concrete);
        for (var p = 0; p < MaxParams; p++)
        {
            if ((t & (1L << (ParamShift + p))) == 0)
                continue;
            if (!me.ParamToFields.TryGetValue(p, out var set))
                me.ParamToFields[p] = set = new();
            set.Add(f);
        }
    }

    private void Call(IlMethod il, IlInstruction x, Summary me, List<Val> stack, Val[] locals, Val[] args, Type? constrained)
    {
        var callee = il.Callee(x) ?? throw new NotSupportedException();
        var ps = callee.GetParameters();
        var newobj = x.Op == OpCodes.Newobj;
        var hasThis = !callee.IsStatic && !newobj;
        var n = ps.Length + (hasThis ? 1 : 0);
        var a = new Val[n];
        for (var i = n - 1; i >= 0; i--)
        {
            if (stack.Count == 0)
            {
                a[i] = new Val(0);
                continue;
            }
            a[i] = stack[^1];
            stack.RemoveAt(stack.Count - 1);
        }
        var off = hasThis ? 1 : 0;
        var type = callee.DeclaringType;
        var all = a.Aggregate(0L, (acc, v) => acc | v.T);
        long result = 0;

        // An anonymous reply object built in the IPC code: its free-text members are read by other plugins.
        if (newobj && type is { Name: var an } && an.Contains("AnonymousType", StringComparison.Ordinal)
            && IlMethod.Owner(il.Method) is var owner && il.Method.DeclaringType?.Namespace == IpcNamespace)
        {
            for (var i = 0; i < ps.Length; i++)
                if (TextMembers.Contains(ps[i].Name ?? ""))
                    Reach(il, x, me, a[i].T, EnumBit, $"IPC reply {owner}.{ps[i].Name}");
        }

        // Sinks: (argument index in a) -> which taints count there.
        foreach (var (idx, mask, name) in Sinks(callee, ps, off))
        {
            // A Diag delegate or method writes developer detail: raw names are fine there, paths are not.
            var diag = name.Contains("Diag", StringComparison.Ordinal) || (hasThis && a[0].Origin?.Contains("Diag", StringComparison.Ordinal) == true);
            Reach(il, x, me, a[idx].T, diag ? mask & PathBit : mask, diag ? name + " (diag)" : name);
        }

        if (type?.Assembly == plugin && callee.GetMethodBody() is not null)
        {
            var s = SummaryOf(callee is MethodInfo { IsGenericMethod: true } g ? g.GetGenericMethodDefinition() : callee);
            foreach (var (p, mask) in s.SinkParams.ToList())
                if (p < a.Length)
                    Reach(il, x, me, a[p].T, callee.Name.Contains("Diag", StringComparison.Ordinal) ? mask & PathBit : mask,
                        (callee.Name.StartsWith("set_", StringComparison.Ordinal) ? ReplyText(type, callee.Name[4..]) : null) ?? $"{IlMethod.Name(callee)} (arg {p})");
            foreach (var (p, set) in s.ParamToFields.ToList())
                if (p < a.Length)
                    foreach (var f in set.ToList())
                        StoreField(me, f, a[p].T);
            result = s.ReturnConst;
            for (var p = 0; p < a.Length && p < MaxParams; p++)
                if ((s.ReturnParams & (1L << p)) != 0)
                    result |= a[p].T;
            if (type!.Name == "LogText")
                result &= ~EnumBit; // Readable / StateAndReason turn enum names into words
        }
        else if (Sanitizer(callee))
        {
            result = 0;
        }
        else
        {
            if (PathSource(callee))
                result |= PathBit;
            if (callee.Name is "ToString" or "GetName" or "Format" && (Compound(constrained) || Compound(type) || type == typeof(Enum)))
                result |= (Compound(constrained) || Compound(type) ? EnumBit : 0) | all;
            if (Propagates(callee))
            {
                result |= all;
                var appended = a.Skip(off).Aggregate(0L, (acc, v) => acc | v.T);
                if (callee is MethodInfo { IsGenericMethod: true } gm && callee.Name.StartsWith("AppendFormatted", StringComparison.Ordinal)
                    && Compound(gm.GetGenericArguments()[0]))
                    appended |= EnumBit;
                if (hasThis && Mutates(callee))
                {
                    var r = a[0];
                    r.T |= appended;
                    if (r.AddrLocal >= 0)
                        locals[r.AddrLocal].T |= appended;
                    if (r.AddrArg >= 0 && r.AddrArg < args.Length)
                        args[r.AddrArg].T |= appended;
                }
            }
        }

        // Numbers and flags carry no text.
        if (callee is MethodInfo { ReturnType: var ret } && (ret.IsPrimitive || ret.IsEnum))
            result = 0;
        if (newobj)
            stack.Add(new Val(Propagates(callee) ? all : 0));
        else if (callee is MethodInfo { ReturnType: var rt } && rt != typeof(void))
            stack.Add(new Val(result) { Origin = callee.Name.StartsWith("get_", StringComparison.Ordinal) ? callee.Name[4..] : null });
    }

    private void Reach(IlMethod il, IlInstruction x, Summary me, long t, long mask, string sink)
    {
        if (collect && (t & mask & Concrete) != 0)
            found.Add(new Violation(IlMethod.Owner(il.Method), il.Method.DeclaringType?.Namespace ?? "", x.Offset, sink, t & mask & Concrete, Near(il, x)));
        for (var p = 0; p < MaxParams; p++)
            if ((t & (1L << (ParamShift + p))) != 0)
                me.SinkParams[p] = me.SinkParams.GetValueOrDefault(p) | mask;
    }

    /// <summary>The closest string literal before an instruction, to find the source line.</summary>
    private static string Near(IlMethod il, IlInstruction x)
    {
        var i = il.IndexAt[x.Offset];
        for (var j = i; j >= 0 && j > i - 40; j--)
            if (il.String(il.Instructions[j]) is { Length: > 2 } s)
                return s.Length > 60 ? s[..60] : s;
        return string.Empty;
    }

    private static IEnumerable<(int Index, long Mask, string Name)> Sinks(MethodBase m, ParameterInfo[] ps, int off)
    {
        var t = m.DeclaringType;
        if (t is null)
            yield break;
        var textArgs = ps.Select((p, i) => (p, i)).Where(z => IsText(z.p.ParameterType)).Select(z => z.i + off).ToList();
        if (t.FullName == "Emptor.Logging.EmptorLog" && m.Name is "Info" or "Warn" or "Summary" or "Diag")
        {
            foreach (var i in textArgs)
                yield return (i, Concrete, $"EmptorLog.{m.Name}");
        }
        else if (typeof(Delegate).IsAssignableFrom(t) && m.Name == "Invoke" && m is MethodInfo { ReturnType: var r } && r == typeof(void))
        {
            foreach (var i in textArgs)
                yield return (i, Concrete, $"a {t.Name} log delegate");
        }
        else if (t.Name is "IChatGui" || (t.Name == "Notification" && m.Name.StartsWith("set_", StringComparison.Ordinal)))
        {
            foreach (var i in textArgs)
                yield return (i, Concrete, $"{t.Name}.{m.Name}");
        }
        else if (t.Name == "ImGui" && (m.Name.StartsWith("Text", StringComparison.Ordinal) || m.Name is "SetTooltip" or "BulletText" or "LabelText"))
        {
            foreach (var i in textArgs)
                yield return (i, PathBit, $"ImGui.{m.Name}");
        }
    }

    private const string IpcNamespace = "Emptor.Ipc";

    // Reply members that carry sentences for a person (codes such as "state" or "stoppedReason" are machine values).
    private static readonly HashSet<string> TextMembers = new(StringComparer.OrdinalIgnoreCase)
        { "message", "reason", "error", "note", "notes", "warning", "warnings", "text", "summary", "activity" };

    /// <summary>"IPC reply OrderDto.Message" for a free-text member of a reply DTO declared in the IPC code.</summary>
    private static string? ReplyText(Type? t, string member)
        => t is { Namespace: IpcNamespace, DeclaringType: not null } && TextMembers.Contains(member) ? $"IPC reply {t.Name}.{member}" : null;

    private static string PropertyName(string field)
        => field.StartsWith('<') && field.IndexOf('>') is > 1 and var close ? field[1..close] : field;

    /// <summary>An enum with a name that isn't a plain word ("OccupiedInEvent", "Occupied30"): its ToString() isn't readable text.</summary>
    private static bool Compound(Type? t)
        => t is { IsEnum: true } && Enum.GetNames(t).Any(n => n.Skip(1).Any(c => char.IsUpper(c) || char.IsDigit(c)));

    private static bool IsText(Type t)
        => t == typeof(string) || t.Name is "ImU8String" or "SeString" or "ReadOnlySpan`1" || t.Name.EndsWith("InterpolatedStringHandler", StringComparison.Ordinal)
           || (t.IsByRef && IsText(t.GetElementType()!));

    private static bool Sanitizer(MethodBase m)
        => (m.DeclaringType == typeof(Path) && m.Name is "GetFileName" or "GetFileNameWithoutExtension" or "GetExtension" or "GetRelativePath")
           || (typeof(FileSystemInfo).IsAssignableFrom(m.DeclaringType) && m.Name is "get_Name" or "get_Extension");

    private static bool PathSource(MethodBase m)
    {
        var t = m.DeclaringType;
        if (t == typeof(Path))
            return m.Name is "Combine" or "Join" or "GetFullPath" or "GetDirectoryName" or "GetTempPath" or "GetTempFileName";
        if (typeof(FileSystemInfo).IsAssignableFrom(t))
            return m.Name is "get_FullName" or "get_DirectoryName" or "ToString" or "get_Directory" or "get_Parent";
        if (t == typeof(Environment))
            return m.Name is "GetFolderPath" or "get_CurrentDirectory" or "get_ProcessPath";
        if (t == typeof(AppContext))
            return m.Name == "get_BaseDirectory";
        if (t == typeof(Directory))
            return m.Name is "GetFiles" or "EnumerateFiles" or "GetDirectories" or "EnumerateDirectories" or "GetFileSystemEntries" or "GetCurrentDirectory";
        if (typeof(Assembly).IsAssignableFrom(t))
            return m.Name == "get_Location";
        if (t?.Name.Contains("DalamudPluginInterface", StringComparison.Ordinal) == true)
            return m.Name is "GetPluginConfigDirectory" or "get_ConfigDirectory" or "get_ConfigFile" or "get_AssemblyLocation";
        return false;
    }

    private static bool Propagates(MethodBase m)
    {
        var t = m.DeclaringType;
        if (t is null)
            return false;
        if (t == typeof(string) || t == typeof(System.Text.StringBuilder) || t == typeof(object) || t == typeof(Enumerable)
            || t == typeof(Path) || (typeof(FileSystemInfo).IsAssignableFrom(t) && m.IsConstructor) || t == typeof(Convert))
            return true;
        if (t.Name is "ImU8String" || t.Name.EndsWith("InterpolatedStringHandler", StringComparison.Ordinal))
            return true;
        if (t.IsGenericType && t.GetGenericTypeDefinition() is var g && (g == typeof(List<>) || g == typeof(Nullable<>) || g == typeof(IEnumerable<>)))
            return true;
        return m.Name == "op_Implicit";
    }

    private static bool Mutates(MethodBase m)
        => m.Name.StartsWith("Append", StringComparison.Ordinal) || m.Name is "Add" or "AddRange" or "Insert" or ".ctor";

    private static Type? Resolve(IlMethod il, int token)
    {
        try
        {
            var m = il.Method;
            return m.Module.ResolveType(token,
                m.DeclaringType?.IsGenericType == true ? m.DeclaringType.GetGenericArguments() : null,
                m.IsGenericMethod ? m.GetGenericArguments() : null);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static List<Val> Copy(List<Val> s) => s.ToList();

    private static List<Val> Merge(List<Val> a, List<Val> b)
    {
        if (a.Count != b.Count)
            return a.Count >= b.Count ? a.ToList() : b.ToList();
        return a.Zip(b, (x, y) => ReferenceEquals(x, y) ? x : new Val(x.T | y.T)
        {
            AddrLocal = x.AddrLocal == y.AddrLocal ? x.AddrLocal : -1,
            Origin = x.Origin == y.Origin ? x.Origin : null,
        }).ToList();
    }

    private static int? LdArg(OpCode op, IlInstruction x)
        => op == OpCodes.Ldarg_0 ? 0 : op == OpCodes.Ldarg_1 ? 1 : op == OpCodes.Ldarg_2 ? 2 : op == OpCodes.Ldarg_3 ? 3
            : op == OpCodes.Ldarg || op == OpCodes.Ldarg_S ? (int)x.Operand : null;

    private static int? StArg(OpCode op, IlInstruction x) => op == OpCodes.Starg || op == OpCodes.Starg_S ? (int)x.Operand : null;

    private static int? LdLoc(OpCode op, IlInstruction x)
        => op == OpCodes.Ldloc_0 ? 0 : op == OpCodes.Ldloc_1 ? 1 : op == OpCodes.Ldloc_2 ? 2 : op == OpCodes.Ldloc_3 ? 3
            : op == OpCodes.Ldloc || op == OpCodes.Ldloc_S ? (int)x.Operand : null;

    private static int? StLoc(OpCode op, IlInstruction x)
        => op == OpCodes.Stloc_0 ? 0 : op == OpCodes.Stloc_1 ? 1 : op == OpCodes.Stloc_2 ? 2 : op == OpCodes.Stloc_3 ? 3
            : op == OpCodes.Stloc || op == OpCodes.Stloc_S ? (int)x.Operand : null;

    private static int Pops(StackBehaviour b) => b switch
    {
        StackBehaviour.Pop0 or StackBehaviour.Varpop => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8
            or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        _ => 3,
    };

    private static int Pushes(StackBehaviour b) => b switch
    {
        StackBehaviour.Push0 or StackBehaviour.Varpush => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    };
}
