using Mono.Cecil;
#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

namespace ManagedILInterpreter;

// CLI stack types. A bool or byte is an I4, and a ulong occupies an I8 slot.
internal enum WideKind : byte { None, I4, I8, Signed, Unsigned }

internal readonly struct WideValue(Int128 value)
{
    internal Int128 Signed => value;
    internal int I4 => unchecked((int)value);
    internal long I8 => unchecked((long)value);
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
    internal UInt128 Unsigned => new(value.High, value.Low);
    public static implicit operator WideValue(UInt128 v) => new(new Int128(v.High, v.Low));
#else
    internal UInt128 Unsigned => unchecked((UInt128)value);
    public static implicit operator WideValue(UInt128 v) => new(unchecked((Int128)v));
#endif
    public static implicit operator WideValue(Int128 v) => new(v);
    public static implicit operator WideValue(int v) => new(v);
    public static implicit operator WideValue(long v) => new(v);

    internal static WideKind Kind(TypeReference type) => type.MetadataType switch
    {
        MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Boolean or MetadataType.Byte => WideKind.I4,
        MetadataType.Int64 or MetadataType.UInt64 => WideKind.I8,
        MetadataType.ValueType when type.FullName == "System.Int128" && ManagedBcl.IsWideNumericType(type) => WideKind.Signed,
        MetadataType.ValueType when type.FullName == "System.UInt128" && ManagedBcl.IsWideNumericType(type) => WideKind.Unsigned,
        _ => WideKind.None
    };

    internal static bool TryRead(object? item, WideKind kind, out WideValue word)
    {
        switch (kind)
        {
            case WideKind.I4 when item is int i: word = i; return true;
            case WideKind.I8 when item is long l: word = l; return true;
            case WideKind.Signed when item is Int128 s: word = s; return true;
            case WideKind.Unsigned when item is UInt128 u: word = u; return true;
            default: word = default; return false;
        }
    }

    internal object Box(WideKind kind) => kind switch
    {
        WideKind.I4 => (object)I4,
        WideKind.I8 => (object)I8,
        WideKind.Signed => (object)Signed,
        WideKind.Unsigned => (object)Unsigned,
        _ => throw new InvalidOperationException()
    };
}

internal partial class ManagedVm
{
    private readonly Dictionary<MethodReference, ManagedBcl.WideOperator?> wideOperators = new();
    internal bool CanEnterWideCall => depth < limits.MaximumCallDepth;

    // The plan checked that this is an ordinary static field of its own class.
    // Read the current slot on every access, including writes between calls.
    internal object? ReadWideStatic(FieldDefinition field) =>
        initializedTypes.TryGetValue(field.DeclaringType, out var state) && state.Fields.TryGetValue(field, out var value)
            ? value : ReadField(field, GenericContext.Empty, null);

    // Only previously dispatched methods on the same initialized type can take
    // typed arguments directly. Leave recursion and depth failures to Call.
    internal bool TryWideCall(MethodDefinition callee, WideValue[] caller, int slot)
    {
        if (depth >= limits.MaximumCallDepth - 1 || !directCalls.TryGetValue(callee, out var cache) ||
            cache is not { HasIdleWideFrame: true } || !initializedTypes.ContainsKey(callee.DeclaringType))
            return false;
        CheckHostStack();
        depth++;
        try
        {
            Tick();
            cache.ExecuteWide(caller, slot);
            return true;
        }
        finally { depth--; }
    }

    internal ManagedBcl.WideOperator? WideBinding(MethodReference site)
    {
        if (!wideOperators.TryGetValue(site, out var op))
        {
            if (GetType() != typeof(ManagedVm) || !assemblies.IsFixedImage(site.Module) ||
                site.MetadataToken is not { TokenType: TokenType.MemberRef, RID: > 0 } ||
                PackageAssemblies.Scope(site.DeclaringType).Name is not
                    ("System.Runtime" or "System.Private.CoreLib" or "mscorlib" or "netstandard")) return null;
            wideOperators.Add(site, op = ManagedBcl.BindWideOperator(site));
        }
        return op;
    }

    internal bool TryWideOperator(MethodReference site, Stack<object?> stack)
    {
        var op = WideBinding(site);
        if (op == null || !CanEnterWideCall || stack.Count < site.Parameters.Count) return false;
        object? right = null;
        WideValue b = default;
        if (op.Right != WideKind.None)
        {
            if (!WideValue.TryRead(stack.Peek(), op.Right, out b)) return false;
            right = stack.Pop();
        }
        if (!WideValue.TryRead(stack.Peek(), op.Left, out var a))
        {
            if (op.Right != WideKind.None) stack.Push(right);
            return false;
        }
        CheckHostStack();
        Tick(); // DispatchCall. The call instruction itself was charged by Frame.Run.
        stack.Pop();
        stack.Push(op.Apply(a, b).Box(op.Result));
        return true;
    }
}

internal static partial class ManagedBcl
{
    internal sealed record WideOperator(WideKind Left, WideKind Right, WideKind Result,
        Func<WideValue, WideValue, WideValue> Apply);

    internal static WideOperator? BindWideOperator(MethodReference site)
    {
        if (site.HasThis || !ValidScalarSignature(site) || !site.DeclaringType.IsValueType ||
            site.Parameters.Count is < 1 or > 2 || !site.ReturnType.IsValueType ||
            site.Parameters.Any(p => !p.ParameterType.IsValueType)) return null;

        // Checked conversions and division stay on the exception-aware BCL path.
        Func<WideValue, WideValue, WideValue>? apply = site.FullName switch
        {
            "System.Int128 System.Int128::op_Implicit(System.Int32)" => (a, _) => a,
            "System.Int128 System.Int128::op_Implicit(System.Int64)" => (a, _) => a,
            "System.Int128 System.Int128::op_Implicit(System.UInt32)" => (a, _) => (Int128)unchecked((uint)a.I4),
            "System.Int128 System.Int128::op_Implicit(System.UInt64)" => (a, _) => (Int128)unchecked((ulong)a.I8),
            "System.UInt128 System.UInt128::op_Implicit(System.UInt64)" => (a, _) => (UInt128)unchecked((ulong)a.I8),
            "System.UInt128 System.UInt128::op_Implicit(System.Byte)" => (a, _) => (int)unchecked((byte)a.I4),
            "System.UInt128 System.UInt128::op_Explicit(System.Int32)" => (a, _) => a,
            "System.UInt128 System.UInt128::op_Explicit(System.Int64)" => (a, _) => a,
            "System.Int64 System.Int128::op_Explicit(System.Int128)" => (a, _) => a.I8,
            "System.Int32 System.Int128::op_Explicit(System.Int128)" => (a, _) => a.I4,
            "System.UInt32 System.Int128::op_Explicit(System.Int128)" => (a, _) => a.I4,
            "System.UInt32 System.UInt128::op_Explicit(System.UInt128)" => (a, _) => a.I4,
            "System.UInt128 System.Int128::op_Explicit(System.Int128)" => (a, _) => a,
            "System.Int128 System.UInt128::op_Explicit(System.UInt128)" => (a, _) => a,
            "System.UInt64 System.UInt128::op_Explicit(System.UInt128)" => (a, _) => a.I8,
            "System.Int128 System.Int128::op_UnaryNegation(System.Int128)" => (a, _) => unchecked(-a.Signed),
            "System.Int128 System.Int128::op_OnesComplement(System.Int128)" => (a, _) => ~a.Signed,
            "System.Int128 System.Int128::op_LeftShift(System.Int128,System.Int32)" => (a, b) => a.Signed << b.I4,
            "System.Int128 System.Int128::op_RightShift(System.Int128,System.Int32)" => (a, b) => a.Signed >> b.I4,
            "System.Int128 System.Int128::op_Multiply(System.Int128,System.Int128)" => (a, b) => unchecked(a.Signed * b.Signed),
            "System.UInt128 System.UInt128::op_RightShift(System.UInt128,System.Int32)" => (a, b) => a.Unsigned >> b.I4,
            "System.UInt128 System.UInt128::op_LeftShift(System.UInt128,System.Int32)" => (a, b) => a.Unsigned << b.I4,
            "System.Int128 System.Int128::op_Addition(System.Int128,System.Int128)" => (a, b) => unchecked(a.Signed + b.Signed),
            "System.Int128 System.Int128::op_Subtraction(System.Int128,System.Int128)" => (a, b) => unchecked(a.Signed - b.Signed),
            "System.Int128 System.Int128::op_BitwiseAnd(System.Int128,System.Int128)" => (a, b) => a.Signed & b.Signed,
            "System.Int128 System.Int128::op_ExclusiveOr(System.Int128,System.Int128)" => (a, b) => a.Signed ^ b.Signed,
            "System.Boolean System.Int128::op_LessThan(System.Int128,System.Int128)" => (a, b) => a.Signed < b.Signed ? 1 : 0,
            "System.Boolean System.Int128::op_LessThanOrEqual(System.Int128,System.Int128)" => (a, b) => a.Signed <= b.Signed ? 1 : 0,
            "System.Boolean System.Int128::op_GreaterThan(System.Int128,System.Int128)" => (a, b) => a.Signed > b.Signed ? 1 : 0,
            "System.Boolean System.Int128::op_GreaterThanOrEqual(System.Int128,System.Int128)" => (a, b) => a.Signed >= b.Signed ? 1 : 0,
            "System.Boolean System.Int128::op_Equality(System.Int128,System.Int128)" => (a, b) => a.Signed == b.Signed ? 1 : 0,
            "System.Boolean System.Int128::op_Inequality(System.Int128,System.Int128)" => (a, b) => a.Signed != b.Signed ? 1 : 0,
            "System.UInt128 System.UInt128::op_Addition(System.UInt128,System.UInt128)" => (a, b) => unchecked(a.Unsigned + b.Unsigned),
            "System.UInt128 System.UInt128::op_Subtraction(System.UInt128,System.UInt128)" => (a, b) => unchecked(a.Unsigned - b.Unsigned),
            "System.UInt128 System.UInt128::op_Multiply(System.UInt128,System.UInt128)" => (a, b) => unchecked(a.Unsigned * b.Unsigned),
            "System.UInt128 System.UInt128::op_BitwiseAnd(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned & b.Unsigned,
            "System.UInt128 System.UInt128::op_BitwiseOr(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned | b.Unsigned,
            "System.UInt128 System.UInt128::op_Increment(System.UInt128)" => (a, _) => unchecked(a.Unsigned + (UInt128)(byte)1),
            "System.Boolean System.UInt128::op_GreaterThanOrEqual(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned >= b.Unsigned ? 1 : 0,
            "System.Boolean System.UInt128::op_GreaterThan(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned > b.Unsigned ? 1 : 0,
            "System.Boolean System.UInt128::op_LessThan(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned < b.Unsigned ? 1 : 0,
            "System.Boolean System.UInt128::op_Equality(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned == b.Unsigned ? 1 : 0,
            "System.Boolean System.UInt128::op_Inequality(System.UInt128,System.UInt128)" => (a, b) => a.Unsigned != b.Unsigned ? 1 : 0,
            _ => null
        };
        if (apply == null) return null;
        var left = WideValue.Kind(site.Parameters[0].ParameterType);
        var right = site.Parameters.Count == 2 ? WideValue.Kind(site.Parameters[1].ParameterType) : WideKind.None;
        var result = WideValue.Kind(site.ReturnType);
        if (left == WideKind.None || result == WideKind.None || (site.Parameters.Count == 2 && right == WideKind.None))
            return null;
        return new(left, right, result, apply);
    }
}
