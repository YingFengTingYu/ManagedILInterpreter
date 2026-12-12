using Mono.Cecil;
#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

namespace ManagedILInterpreter;

internal partial class ManagedVm
{
    // The CLI stack uses int32 for Boolean/Byte and signed slots for unsigned
    // primitives. Bind only immutable MemberRefs, keeping the normal conversion
    // and dispatch path for unrecognized signatures or stack representations.
    private readonly Dictionary<MethodReference, ManagedBcl.WideOperator?> wideOperators = new();

    internal bool TryWideOperator(MethodReference site, Stack<object?> stack)
    {
        if (!wideOperators.TryGetValue(site, out var op))
        {
            if (GetType() != typeof(ManagedVm) || !assemblies.IsFixedImage(site.Module) ||
                site.MetadataToken is not { TokenType: TokenType.MemberRef, RID: > 0 } ||
                PackageAssemblies.Scope(site.DeclaringType).Name is not
                    ("System.Runtime" or "System.Private.CoreLib" or "mscorlib" or "netstandard")) return false;
            wideOperators.Add(site, op = ManagedBcl.BindWideOperator(site));
        }
        if (op == null || depth >= limits.MaximumCallDepth || stack.Count < site.Parameters.Count) return false;

        bool binary = site.Parameters.Count == 2;
        object? right = binary ? stack.Pop() : null;
        var value = op(stack.Peek(), right);
        if (value == null)
        {
            if (binary) stack.Push(right);
            return false;
        }
        CheckHostStack();
        Tick(); // DispatchCall. The call instruction itself was charged by Frame.Run.
        stack.Pop();
        stack.Push(value);
        return true;
    }
}

internal static partial class ManagedBcl
{
    internal delegate object? WideOperator(object? a, object? b);

    internal static WideOperator? BindWideOperator(MethodReference site)
    {
        if (site.HasThis || !ValidScalarSignature(site) || !site.DeclaringType.IsValueType ||
            site.Parameters.Count is < 1 or > 2 || !site.ReturnType.IsValueType ||
            site.Parameters.Any(p => !p.ParameterType.IsValueType)) return null;

        // Only non-throwing operations. In particular, checked conversions,
        // division and calls via constrained or indirect sites use DispatchCall.
        return site.FullName switch
        {
            "System.Int128 System.Int128::op_Implicit(System.Int32)" => (x, _) => x is int v ? (Int128)v : null,
            "System.Int128 System.Int128::op_Implicit(System.Int64)" => (x, _) => x is long v ? (Int128)v : null,
            "System.UInt128 System.UInt128::op_Implicit(System.UInt64)" => (x, _) => x is long v ? (UInt128)unchecked((ulong)v) : null,
            "System.UInt128 System.UInt128::op_Implicit(System.Byte)" => (x, _) => x is int v ? (UInt128)unchecked((byte)v) : null,
            "System.UInt128 System.UInt128::op_Explicit(System.Int32)" => (x, _) => x is int v ? unchecked((UInt128)v) : null,
            "System.UInt128 System.Int128::op_Explicit(System.Int128)" => (x, _) => x is Int128 v ? unchecked((UInt128)v) : null,
            "System.Int128 System.UInt128::op_Explicit(System.UInt128)" => (x, _) => x is UInt128 v ? unchecked((Int128)v) : null,
            "System.UInt64 System.UInt128::op_Explicit(System.UInt128)" => (x, _) => x is UInt128 v ? unchecked((long)(ulong)v) : null,
            "System.Int128 System.Int128::op_UnaryNegation(System.Int128)" => (x, _) => x is Int128 v ? unchecked(-v) : null,
            "System.UInt128 System.UInt128::op_RightShift(System.UInt128,System.Int32)" => (x, y) => x is UInt128 a && y is int b ? a >> b : null,
            "System.UInt128 System.UInt128::op_LeftShift(System.UInt128,System.Int32)" => (x, y) => x is UInt128 a && y is int b ? a << b : null,
            "System.Int128 System.Int128::op_Addition(System.Int128,System.Int128)" => Signed((a,b) => unchecked(a + b)),
            "System.Int128 System.Int128::op_Subtraction(System.Int128,System.Int128)" => Signed((a,b) => unchecked(a - b)),
            "System.Int128 System.Int128::op_BitwiseAnd(System.Int128,System.Int128)" => Signed((a,b) => a & b),
            "System.Int128 System.Int128::op_ExclusiveOr(System.Int128,System.Int128)" => Signed((a,b) => a ^ b),
            "System.Boolean System.Int128::op_LessThan(System.Int128,System.Int128)" => Signed((a,b) => a < b ? 1 : 0),
            "System.Boolean System.Int128::op_LessThanOrEqual(System.Int128,System.Int128)" => Signed((a,b) => a <= b ? 1 : 0),
            "System.Boolean System.Int128::op_GreaterThan(System.Int128,System.Int128)" => Signed((a,b) => a > b ? 1 : 0),
            "System.Boolean System.Int128::op_GreaterThanOrEqual(System.Int128,System.Int128)" => Signed((a,b) => a >= b ? 1 : 0),
            "System.Boolean System.Int128::op_Equality(System.Int128,System.Int128)" => Signed((a,b) => a == b ? 1 : 0),
            "System.Boolean System.Int128::op_Inequality(System.Int128,System.Int128)" => Signed((a,b) => a != b ? 1 : 0),
            "System.UInt128 System.UInt128::op_Addition(System.UInt128,System.UInt128)" => Unsigned((a,b) => unchecked(a + b)),
            "System.UInt128 System.UInt128::op_Subtraction(System.UInt128,System.UInt128)" => Unsigned((a,b) => unchecked(a - b)),
            "System.UInt128 System.UInt128::op_Multiply(System.UInt128,System.UInt128)" => Unsigned((a,b) => unchecked(a * b)),
            "System.UInt128 System.UInt128::op_BitwiseAnd(System.UInt128,System.UInt128)" => Unsigned((a,b) => a & b),
            "System.Boolean System.UInt128::op_GreaterThan(System.UInt128,System.UInt128)" => Unsigned((a,b) => a > b ? 1 : 0),
            "System.Boolean System.UInt128::op_LessThan(System.UInt128,System.UInt128)" => Unsigned((a,b) => a < b ? 1 : 0),
            "System.Boolean System.UInt128::op_Equality(System.UInt128,System.UInt128)" => Unsigned((a,b) => a == b ? 1 : 0),
            "System.Boolean System.UInt128::op_Inequality(System.UInt128,System.UInt128)" => Unsigned((a,b) => a != b ? 1 : 0),
            _ => null
        };

        static WideOperator Signed(Func<Int128, Int128, object> f) =>
            (x, y) => x is Int128 a && y is Int128 b ? f(a, b) : null;
        static WideOperator Unsigned(Func<UInt128, UInt128, object> f) =>
            (x, y) => x is UInt128 a && y is UInt128 b ? f(a, b) : null;
    }
}
