using Mono.Cecil;
#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

namespace ManagedILInterpreter;

internal enum ScalarOp : byte { None, BigMul, DivRem, Abs, Bits, Compare, DivideWide, DivRemWide, MaxWide, ObjectConstructor }

internal static partial class ManagedBcl
{
    internal static ScalarOp ScalarOperation(MethodReference site)
    {
        if (!ValidScalarSignature(site) || site.HasThis != (site.Name is "CompareTo" or ".ctor")) return ScalarOp.None;
        // The tuple's arguments have their own assembly identities.
        if (site.Name == "DivRem" && (TupleFields(site.ReturnType) is not [var first, var second] ||
            !Matches(first, site.DeclaringType) || !Matches(second, first))) return ScalarOp.None;
        return site.FullName switch
        {
            "System.Int64 System.Math::BigMul(System.Int64,System.Int64,System.Int64&)" => ScalarOp.BigMul,
            "System.ValueTuple`2<System.Int64,System.Int64> System.Int64::DivRem(System.Int64,System.Int64)" => ScalarOp.DivRem,
            "System.Int64 System.Math::Abs(System.Int64)" => ScalarOp.Abs,
            "System.UInt64 System.BitConverter::DoubleToUInt64Bits(System.Double)" => ScalarOp.Bits,
            "System.Int32 System.Int128::CompareTo(System.Int128)" => ScalarOp.Compare,
            "System.UInt128 System.UInt128::op_Division(System.UInt128,System.UInt128)" => ScalarOp.DivideWide,
            "System.ValueTuple`2<System.UInt128,System.UInt128> System.UInt128::DivRem(System.UInt128,System.UInt128)" => ScalarOp.DivRemWide,
            "System.UInt128 System.UInt128::get_MaxValue()" => ScalarOp.MaxWide,
            "System.Void System.Object::.ctor()" => ScalarOp.ObjectConstructor,
            _ => ScalarOp.None
        };
    }
}

internal partial class ManagedVm
{
    internal sealed record ScalarSite(ScalarOp Op, TypeReference[]? Fields);
    private readonly Dictionary<MethodReference, ScalarSite> scalarSites = [];

    // Populate only after an ordinary call has passed the session's capability,
    // identity and overload checks. Never retain generated or collectible metadata.
    private void RememberScalarSite(MethodReference site)
    {
        if (site.Name is not ("BigMul" or "DivRem" or "Abs" or "DoubleToUInt64Bits" or "CompareTo" or
                "op_Division" or "get_MaxValue" or ".ctor") || scalarSites.Count >= 512 || scalarSites.ContainsKey(site) ||
            site.MetadataToken is not { TokenType: TokenType.MemberRef, RID: > 0 } ||
            GetType() != typeof(ManagedVm) || !assemblies.IsFixedImage(site.Module) || site.ContainsGenericParameter)
            return;
        var op = ManagedBcl.ScalarOperation(site);
        if (op != ScalarOp.None)
            scalarSites.Add(site, new(op, ManagedBcl.TupleFields(site.ReturnType)));
    }

    internal ScalarSite? ScalarBinding(MethodReference method) =>
        scalarSites.TryGetValue(method, out var site) ? site : null;

    // A fused instruction sequence must not straddle a time or budget check.
    // On a miss, fall back before consuming any caller operands.
    internal bool CanFuseCall(int cost) => depth < limits.MaximumCallDepth &&
        instructions <= limits.MaximumInstructions - cost && (instructions & BudgetCheckMask) + cost <= BudgetCheckMask &&
        PortableHostUtilities.TryEnsureSufficientExecutionStack();
}

internal static partial class IlMachine
{
    private sealed partial class Frame
    {
        // For ldloca/ldarga immediately followed by BigMul, the out parameter
        // is an exact I8 slot and never escapes. Other addresses use the binder.
        private bool TryBigMul(MethodReference site, object?[] storage, int index, out long high)
        {
            high = 0;
            if (Vm.ScalarBinding(site)?.Op != ScalarOp.BigMul ||
                stack.Count < 2 || stack.Peek() is not long right || !Vm.CanFuseCall(2)) return false;
            var saved = stack.Pop();
            if (stack.Peek() is not long left)
            {
                stack.Push(saved);
                return false;
            }
            stack.Pop();
            Vm.Tick(); // call
            Vm.Tick(); // dispatch
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_MATH
            high = PortableScalar.MathBits.BigMul(left, right, out long low);
#else
            high = Math.BigMul(left, right, out long low);
#endif
            storage[index] = low;
            return true;
        }

        private bool TryScalarCall(MethodReference method)
        {
            if (Vm.ScalarBinding(method) is not { } binding || !Vm.CanFuseCall(1) ||
                stack.Count < method.Parameters.Count + (method.HasThis ? 1 : 0)) return false;
            object result;
            switch (binding.Op)
            {
                case ScalarOp.ObjectConstructor when stack.Peek() is GuestObject { IsStruct: false }:
                    Vm.Tick();
                    stack.Pop();
                    return true;
                case ScalarOp.MaxWide:
                    result = UInt128.MaxValue;
                    break;
                case ScalarOp.Abs when stack.Peek() is long value && value != long.MinValue:
                    stack.Pop();
                    result = Math.Abs(value);
                    break;
                case ScalarOp.Bits when stack.Peek() is double number:
                    stack.Pop();
                    result = BitConverter.DoubleToInt64Bits(number); // unsigned I8 on the IL stack
                    break;
                case ScalarOp.Compare when stack.Peek() is Int128 other:
                {
                    var saved = stack.Pop();
                    if (stack.Peek() is not TypedStorageReference slot || (slot.Owner != arguments && slot.Owner != locals) ||
                        slot.Value is not Int128 receiver)
                    {
                        stack.Push(saved);
                        return false;
                    }
                    stack.Pop();
                    result = receiver.CompareTo(other);
                    break;
                }
                case ScalarOp.DivRem when stack.Peek() is long divisor && divisor != 0:
                {
                    var saved = stack.Pop();
                    if (stack.Peek() is not long left || left == long.MinValue && divisor == -1)
                    {
                        stack.Push(saved);
                        return false;
                    }
                    stack.Pop();
                    long quotient = Math.DivRem(left, divisor, out long remainder);
                    result = new ManagedBcl.GuestTuple(Vm, method.ReturnType, binding.Fields!, [quotient, remainder]);
                    break;
                }
                case ScalarOp.DivideWide or ScalarOp.DivRemWide when stack.Peek() is UInt128 right && right != default(UInt128):
                {
                    var saved = stack.Pop();
                    if (stack.Peek() is not UInt128 left)
                    {
                        stack.Push(saved);
                        return false;
                    }
                    stack.Pop();
                    if (binding.Op == ScalarOp.DivideWide)
                        result = left / right;
                    else
                    {
                        var (quotient, remainder) = UInt128.DivRem(left, right);
                        result = new ManagedBcl.GuestTuple(Vm, method.ReturnType, binding.Fields!, [quotient, remainder]);
                    }
                    break;
                }
                default: return false;
            }
            Vm.Tick(); // DispatchCall, the call instruction has already been charged.
            stack.Push(result);
            return true;
        }
    }
}
