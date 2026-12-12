using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Emptor.Ipc;

namespace Emptor.Tests.General;

/// <summary>One JSON field a reply can carry: its name, JSON kind and the reply type it sits in.</summary>
internal sealed record IpcField(string Call, string Name, string Kind, string Owner);

/// <summary>
/// Every field each IPC call can reply with, read from the code: the IL of the gate's handler and everything it
/// calls inside EmptorIpc (anonymous reply objects, Serialize&lt;T&gt; DTOs), walked down to the leaves.
/// </summary>
internal static class IpcShapes
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    private static List<IpcField>? cache;

    public static List<IpcField> All()
    {
        if (cache is not null)
            return cache;
        var env = IpcHarness.NewEnv();
        var fields = new List<IpcField>();
        foreach (var gate in env.Gates.Values.Where(g => g.Func?.Method.ReturnType == typeof(string)))
            fields.AddRange(FieldsOf(gate.Name, gate.Func!.Method));
        return cache = fields;
    }

    public static IEnumerable<IpcField> Of(string call) => All().Where(f => f.Call == call);

    /// <summary>The methods that build each anonymous-object reply's top level (the trip calls build theirs in helpers).</summary>
    private static readonly Dictionary<string, string[]> TopBuilders = new()
    {
        ["Emptor.ParseList"] = new[] { "ParseList" },
        ["Emptor.PlanTrip"] = new[] { "ToPlanDto", "PlanAndReply", "TripRejected" },
        ["Emptor.EstimateTrip"] = new[] { "ToEstimateReply", "PlanAndReply", "TripRejected" },
        ["Emptor.SubmitTrip"] = new[] { "ToTripDto", "TripRejected" },
        ["Emptor.GetTrip"] = new[] { "ToTripDto", "TripRejected" },
        ["Emptor.GetCheapestPerWorld"] = new[] { "CheapestPerWorld", "GetCheapestPerWorld", "TripRejected" },
    };

    /// <summary>The keys a call's reply object can have at its top level.</summary>
    public static HashSet<string> TopLevel(string call)
    {
        var top = new HashSet<string>(StringComparer.Ordinal);
        var env = IpcHarness.NewEnv();
        var handler = env.Gate(call).Func!.Method;
        if (!TopBuilders.TryGetValue(call, out var builders))
        {
            foreach (var t in SerializedTypes(handler).Where(t => !IsAnonymous(t)))
                top.UnionWith(Element(t).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)));
            return top;
        }
        foreach (var m in typeof(EmptorIpc).GetMethods(Any).Where(m => builders.Contains(m.Name)))
        {
            var il = new IlMethod(m);
            var made = il.Instructions.Where(i => i.Op == OpCodes.Newobj).Select(il.Callee).Select(c => c?.DeclaringType).Where(IsAnonymous).Cast<Type>().Distinct().ToList();
            var nested = made.SelectMany(t => t.GetProperties().Select(p => Element(p.PropertyType))).ToHashSet();
            foreach (var t in made.Where(t => !nested.Contains(t)))
                top.UnionWith(t.GetProperties().Select(p => p.Name));
        }
        return top;
    }

    private static IEnumerable<Type> SerializedTypes(MethodBase handler)
    {
        var seen = new HashSet<MethodBase>();
        var todo = new Queue<MethodBase>();
        todo.Enqueue(handler);
        while (todo.Count > 0)
        {
            var m = todo.Dequeue();
            if (!seen.Add(m) || !InIpc(m.DeclaringType) || m.GetMethodBody() is null)
                continue;
            var il = new IlMethod(m);
            foreach (var target in il.Instructions.Select(il.Callee).OfType<MethodBase>())
            {
                if (target.Name == "Serialize" && target.DeclaringType == typeof(JsonSerializer) && target.IsGenericMethod)
                    yield return target.GetGenericArguments()[0];
                if (InIpc(target.DeclaringType))
                    todo.Enqueue(target);
            }
        }
    }

    private static IEnumerable<IpcField> FieldsOf(string call, MethodInfo handler)
    {
        var seen = new HashSet<MethodBase>();
        var todo = new Queue<MethodBase>();
        todo.Enqueue(handler);
        var roots = new HashSet<Type>();
        while (todo.Count > 0)
        {
            var m = todo.Dequeue();
            if (!seen.Add(m) || !InIpc(m.DeclaringType) || m.GetMethodBody() is null)
                continue;
            var il = new IlMethod(m);
            foreach (var ins in il.Instructions)
            {
                MethodBase? target = ins.Op == OpCodes.Ldftn ? Resolve(m, ins) : il.Callee(ins);
                if (target is null)
                    continue;
                if (ins.Op == OpCodes.Newobj && IsAnonymous(target.DeclaringType))
                    roots.Add(target.DeclaringType!);
                if (target.Name == "Serialize" && target.DeclaringType == typeof(JsonSerializer) && target.IsGenericMethod)
                    roots.Add(target.GetGenericArguments()[0]);
                if (InIpc(target.DeclaringType))
                    todo.Enqueue(target is MethodInfo { IsGenericMethod: true } g ? g.GetGenericMethodDefinition() : target);
            }
        }
        var visited = new HashSet<Type>();
        var result = new List<IpcField>();
        foreach (var t in roots)
            Walk(call, t, visited, result);
        return result.Distinct();
    }

    private static MethodBase? Resolve(MethodBase m, IlInstruction ins)
    {
        try
        {
            return m.Module.ResolveMethod((int)ins.Operand);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool InIpc(Type? t)
    {
        for (; t is not null; t = t.DeclaringType)
            if (t == typeof(EmptorIpc))
                return true;
        return false;
    }

    public static bool IsAnonymous(Type? t) => t is not null && t.Name.Contains("AnonymousType", StringComparison.Ordinal);

    private static void Walk(string call, Type t, HashSet<Type> visited, List<IpcField> into)
    {
        t = Element(t);
        if (!IsObject(t) || !visited.Add(t))
            return;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var name = IsAnonymous(t) ? p.Name : JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            into.Add(new IpcField(call, name, Kind(p.PropertyType), IsAnonymous(t) ? "anonymous" : t.Name));
            Walk(call, p.PropertyType, visited, into);
        }
    }

    private static Type Element(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t != typeof(string) && typeof(IEnumerable).IsAssignableFrom(t))
        {
            var e = t.IsArray ? t.GetElementType() : t.GetInterfaces().Append(t)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
            return e is null ? t : Element(e);
        }
        return t;
    }

    private static bool IsObject(Type t)
        => t != typeof(object) && t != typeof(string) && !t.IsPrimitive && !t.IsEnum && t.IsClass
           && (IsAnonymous(t) || t.Assembly == typeof(EmptorIpc).Assembly);

    /// <summary>The JSON token kind a CLR type serialises to with EmptorIpc's options.</summary>
    public static string Kind(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t == typeof(string) || t.IsEnum || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(Guid))
            return "string";
        if (t == typeof(bool))
            return "boolean";
        if (t.IsPrimitive || t == typeof(decimal))
            return "number";
        if (t == typeof(object))
            return "any";
        if (typeof(IEnumerable).IsAssignableFrom(t))
            return "array";
        return "object";
    }
}
