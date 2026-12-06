using System.Reflection;
using System.Reflection.Emit;

namespace Emptor.Tests.General;

/// <summary>One decoded IL instruction.</summary>
internal sealed record IlInstruction(int Offset, OpCode Op, long Operand, int[] Targets, int Next)
{
    public bool IsBranch => Op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch;
}

/// <summary>Decodes a method body's IL, resolving call targets through the method's module.</summary>
internal sealed class IlMethod
{
    private static readonly Dictionary<short, OpCode> Ops = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    public MethodBase Method { get; }
    public MethodBody Body { get; }
    public List<IlInstruction> Instructions { get; } = new();
    public Dictionary<int, int> IndexAt { get; } = new();

    public IlMethod(MethodBase method)
    {
        Method = method;
        Body = method.GetMethodBody()!;
        var il = Body.GetILAsByteArray()!;
        var pos = 0;
        while (pos < il.Length)
        {
            var start = pos;
            short code = il[pos++];
            if (code == 0xFE)
                code = (short)(0xFE00 | il[pos++]);
            var op = Ops[code];
            long operand = 0;
            var targets = Array.Empty<int>();
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                    operand = (sbyte)il[pos++];
                    targets = new[] { pos + (int)operand };
                    break;
                case OperandType.ShortInlineI:
                    operand = op == OpCodes.Ldc_I4_S ? (sbyte)il[pos] : il[pos];
                    pos++;
                    break;
                case OperandType.ShortInlineVar:
                    operand = il[pos++];
                    break;
                case OperandType.InlineVar:
                    operand = BitConverter.ToUInt16(il, pos);
                    pos += 2;
                    break;
                case OperandType.InlineBrTarget:
                    operand = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    targets = new[] { pos + (int)operand };
                    break;
                case OperandType.InlineSwitch:
                    var n = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    var baseAt = pos + 4 * n;
                    targets = Enumerable.Range(0, n).Select(i => baseAt + BitConverter.ToInt32(il, pos + 4 * i)).ToArray();
                    pos = baseAt;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    operand = BitConverter.ToInt64(il, pos);
                    pos += 8;
                    break;
                case OperandType.ShortInlineR:
                    pos += 4;
                    break;
                default:
                    operand = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    break;
            }
            IndexAt[start] = Instructions.Count;
            Instructions.Add(new IlInstruction(start, op, operand, targets, pos));
        }
    }

    public MethodBase? Callee(IlInstruction ins)
    {
        if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt && ins.Op != OpCodes.Newobj)
            return null;
        try
        {
            return Method.Module.ResolveMethod((int)ins.Operand,
                Method.DeclaringType?.IsGenericType == true ? Method.DeclaringType.GetGenericArguments() : null,
                Method.IsGenericMethod ? Method.GetGenericArguments() : null);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public FieldInfo? Field(IlInstruction ins)
    {
        if (ins.Op.OperandType != OperandType.InlineField)
            return null;
        try
        {
            return Method.Module.ResolveField((int)ins.Operand);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public string? String(IlInstruction ins) => ins.Op == OpCodes.Ldstr ? Method.Module.ResolveString((int)ins.Operand) : null;

    /// <summary>Every method with a body declared in the assembly, compiler-generated ones (lambdas, iterators) included.</summary>
    public static IEnumerable<MethodBase> AllMethods(Assembly assembly)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var t in assembly.GetTypes())
        {
            foreach (var m in t.GetMethods(all).Cast<MethodBase>().Concat(t.GetConstructors(all)))
            {
                if (m.GetMethodBody() is not null)
                    yield return m;
            }
        }
    }

    public static string Name(MethodBase m) => $"{m.DeclaringType?.FullName}.{m.Name}";

    /// <summary>The source-level owner of a compiler-generated method: "ConfigWindow.DrawTrip" for "&lt;DrawTrip&gt;b__12_0".</summary>
    public static string Owner(MethodBase m)
    {
        var t = m.DeclaringType;
        while (t is not null && t.Name.Contains('<') && t.DeclaringType is not null)
            t = t.DeclaringType;
        return $"{t?.Name}.{m.Name}";
    }
}
