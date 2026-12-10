using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // A combined delegate retains the original single-cast delegate objects. A caller can
        // observe those identities through GetInvocationList and when Remove leaves one entry.
        private sealed class BclDelegate : IFrameworkValue
        {
            private Invocation? single;
            private BclDelegate[]? leaves;
            public TypeReference Type { get; }
            public int Count => leaves?.Length ?? 1;

            public BclDelegate(TypeReference type, Invocation entry) => (Type, single) = (type, entry);
            public BclDelegate(TypeReference type, BclDelegate[] entries) => (Type, leaves) = (type, entries);
            internal BclDelegate(TypeReference type) => Type = type;
            internal void InitializeSingle(BclDelegate bound)
            {
                if (single != null || leaves != null || bound.single == null || !Matches(Type, bound.Type))
                    throw new VmFaultException("Invalid guest delegate initialization.");
                single = bound.single;
            }
            internal void InitializeInvocationList(object?[] entries)
            {
                if (single != null || leaves != null || entries.Length < 2)
                    throw new VmFaultException("Invalid guest multicast delegate initialization.");
                var values = new BclDelegate[entries.Length];
                for (int i = 0; i < entries.Length; i++)
                {
                    if (entries[i] is not BclDelegate { single: not null } entry || !Matches(Type, entry.Type))
                        throw new VmFaultException("Invalid guest multicast delegate entry.");
                    values[i] = entry;
                }
                leaves = values;
            }
            public BclDelegate Leaf(int index) => leaves == null ? this : leaves[index];
            public Invocation CallAt(int index) => Leaf(index).single!;
            public BclDelegate Clone() => (BclDelegate)MemberwiseClone();

            public void CopyLeaves(BclDelegate[] destination, int start)
            {
                if (leaves == null) destination[start] = this;
                else leaves.CopyTo(destination, start);
            }

            public BclDelegate WithoutRange(int start, int length)
            {
                var remaining = new BclDelegate[Count - length];
                leaves.AsSpan(0, start).CopyTo(remaining);
                leaves.AsSpan(start + length).CopyTo(remaining.AsSpan(start));
                return new BclDelegate(Type, remaining);
            }

            public override bool Equals(object? obj)
            {
                if (ReferenceEquals(this, obj)) return true;
                if (obj is not BclDelegate other || Count != other.Count || !Matches(Type, other.Type)) return false;
                for (int i = 0; i < Count; i++)
                {
                    if (!SameCall(CallAt(i), other.CallAt(i))) return false;
                }
                return true;
            }

            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(ManagedVm.TypeKey(Type), StringComparer.Ordinal);
                for (int i = 0; i < Count; i++)
                {
                    var call = CallAt(i);
                    if (call.Function == null) hash.Add(RuntimeHelpers.GetHashCode(call));
                    else
                    {
                        hash.Add(call.Function.Identity, StringComparer.Ordinal);
                        hash.Add(call.Binding);
                        hash.Add(call.Target == null ? 0 : RuntimeHelpers.GetHashCode(call.Target));
                    }
                }
                return hash.ToHashCode();
            }
        }

        internal static object AllocateDelegate(TypeReference type) => new BclDelegate(type);
        internal static void InitializeDelegate(object target, object?[] invocations) =>
            ((BclDelegate)target).InitializeInvocationList(invocations);
        internal static void InitializeSingleDelegate(object target, object bound) =>
            ((BclDelegate)target).InitializeSingle((BclDelegate)bound);

        private static bool SameCall(Invocation left, Invocation right) => ReferenceEquals(left, right) ||
            left.Function != null && right.Function != null && left.Function.Identity == right.Function.Identity &&
            left.Binding == right.Binding && ReferenceEquals(left.Target, right.Target);

        private static bool TryMulticast(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            string owner = method.DeclaringType.FullName;
            if (owner is not ("System.Delegate" or "System.MulticastDelegate" or "System.ICloneable") ||
                !CapabilityType(method.DeclaringType, owner) || method.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default || method.ExplicitThis)
                return false;
            if (target is BclDelegate callback && method.HasThis)
            {
                if (method.Name == "Clone" && args.Length == 0 && CapabilityType(method.ReturnType, "System.Object"))
                {
                    result = callback.Clone();
                    return true;
                }
                if (owner == "System.ICloneable") return false;
                switch (method.Name, args.Length, method.ReturnType.MetadataType)
                {
                    case ("get_HasSingleTarget", 0, MetadataType.Boolean):
                        result = callback.Count == 1; return true;
                    case ("GetHashCode", 0, MetadataType.Int32):
                        result = callback.GetHashCode(); return true;
                    case ("Equals", 1, MetadataType.Boolean) when CapabilityType(method.Parameters[0].ParameterType, "System.Object"):
                        result = callback.Equals(args[0]); return true;
                }
            }
            if (method.HasThis || owner == "System.ICloneable") return false;
            if (method.Name is "op_Equality" or "op_Inequality" && args.Length == 2 &&
                CapabilityType(method.ReturnType, "System.Boolean") && method.Parameters.All(p => CapabilityType(p.ParameterType, owner)))
            {
                result = Equals(args[0], args[1]) == (method.Name == "op_Equality");
                return true;
            }
            if (owner != "System.Delegate" || !CapabilityType(method.ReturnType, owner)) return false;
            if (method.Name is "Combine" or "Remove" or "RemoveAll" && args.Length == 2 &&
                method.Parameters.All(p => CapabilityType(p.ParameterType, owner)))
            {
                result = MergeDelegates(vm, (BclDelegate?)args[0], (BclDelegate?)args[1], method.Name == "Combine", method.Name == "RemoveAll");
                return true;
            }
            if (method.Name != "Combine" || args.Length != 1) return false;
            var parameter = method.Parameters[0].ParameterType;
            if (parameter is ArrayType { IsVector: true } vector && CapabilityType(vector.ElementType, owner))
            {
                if (args[0] is Array array) result = CombineDelegates(vm, array.Length, i => (BclDelegate?)array.GetValue(i));
                return true;
            }
            if (parameter is GenericInstanceType spanType && CapabilityType(spanType.ElementType, ReadOnlySpanName) &&
                spanType.GenericArguments is [var element] && CapabilityType(element, owner) && args[0] is BclSpan span)
            {
                result = CombineDelegates(vm, span.Length, i => (BclDelegate?)span.Address(vm, i).Value);
                return true;
            }
            return false;
        }

        private static BclDelegate? CombineDelegates(ManagedVm vm, int count, Func<int, BclDelegate?> read)
        {
            BclDelegate? first = null;
            int length = 0;
            for (int i = 0; i < count; i++)
            {
                vm.Tick();
                if (read(i) is not { } item) continue;
                first ??= item;
                CheckDelegateType(first, item);
                length += item.Count;
                CheckLength(length);
            }
            if (first == null || length == first.Count) return first;
            vm.ChargeBlock(length);
            var entries = new BclDelegate[length];
            int start = 0;
            for (int i = 0; i < count; i++)
            {
                if (read(i) is not { } item) continue;
                item.CopyLeaves(entries, start);
                start += item.Count;
            }
            return new BclDelegate(first.Type, entries);
        }

        private static void CheckDelegateType(BclDelegate left, BclDelegate right)
        {
            if (!Matches(left.Type, right.Type)) throw new ArgumentException("Delegate types differ.");
        }

        private static BclDelegate? MergeDelegates(ManagedVm vm, BclDelegate? source, BclDelegate? value, bool combine, bool removeAll = false)
        {
            if (source == null || value == null) return combine ? source ?? value : source;
            CheckDelegateType(source, value);
            if (combine)
            {
                int count = source.Count + value.Count;
                CheckLength(count);
                vm.ChargeBlock(count);
                var entries = new BclDelegate[count];
                source.CopyLeaves(entries, 0);
                value.CopyLeaves(entries, source.Count);
                return new BclDelegate(source.Type, entries);
            }
            if (source.Count < value.Count) return source;
            // Scan from the right. After a match, the remaining suffix is immediately
            // available for matches across the join, just as with repeated rightmost Remove.
            BclDelegate[]? retained = null;
            int suffix = source.Count;
            for (int i = source.Count - 1; i >= 0; i--)
            {
                if (retained != null) retained[--suffix] = source.Leaf(i);
                else suffix = i;
                if (source.Count - suffix < value.Count) continue;
                bool match = true;
                for (int j = 0; j < value.Count; j++)
                {
                    vm.Tick();
                    var leaf = retained == null ? source.Leaf(suffix + j) : retained[suffix + j];
                    if (!SameCall(leaf.CallAt(0), value.CallAt(j))) { match = false; break; }
                }
                if (!match) continue;
                suffix += value.Count;
                int remaining = i + source.Count - suffix;
                if (remaining == 0) return null;
                if (remaining == 1)
                {
                    var last = i == 1 ? source.Leaf(0) : retained == null ? source.Leaf(suffix) : retained[suffix];
                    return removeAll && value.Count == 1 && SameCall(last.CallAt(0), value.CallAt(0)) ? null : last;
                }
                if (!removeAll)
                {
                    vm.ChargeBlock(remaining);
                    return source.WithoutRange(i, value.Count);
                }
                if (retained == null)
                {
                    vm.ChargeBlock(source.Count);
                    retained = new BclDelegate[source.Count];
                    source.CopyLeaves(retained, 0);
                }
            }
            return retained == null ? source : new BclDelegate(source.Type, retained[suffix..]);
        }
    }
}
