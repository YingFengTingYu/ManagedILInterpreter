using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal sealed partial class GuestTuple
        {
            private GuestTuple? RestTuple => Fields.Length == 8 ? GetItem(7) as GuestTuple : null;

            private object? BoxedItem(int index)
            {
                var field = Fields[index];
                return vm.Box(GetItem(index), field);
            }

            // Item?.ToString() and Item?.GetHashCode() can call a mutating struct
            // override on the actual field. Structural comparers receive a boxed copy.
            private object? CallItem(int index, MethodReference method, VmReference? owner)
            {
                GuestTuple Current() => owner == null ? this : (GuestTuple)owner.Value!;
                object? Read() => Current().GetItem(index);
                void Write(object? updated)
                {
                    var current = Current();
                    current.SetItem(index, updated);
                    if (owner != null && !ReferenceEquals(current, owner.Value)) owner.Value = current;
                }

                var field = Fields[index];
                var value = Read();
                if (value == null) return null;
                if (!field.IsValueType) return vm.Call(method, GenericContext.Empty, value, [], true);
                var address = new VmReference(Read, Write, field, (object?)owner ?? this, index);
                return vm.Call(method, GenericContext.Empty, address, [], true, field);
            }

            internal int Length
            {
                get
                {
                    var current = this;
                    int count = 0;
                    while (current.RestTuple is { } tail)
                    {
                        vm.Tick();
                        count = checked(count + 7);
                        current = tail;
                    }
                    return checked(count + current.Fields.Length);
                }
            }

            internal object? Indexed(int index)
            {
                var current = this;
                while (index >= 7 && current.RestTuple is { } tail)
                {
                    vm.Tick();
                    index -= 7;
                    current = tail;
                }
                if ((uint)index >= (uint)current.Fields.Length) throw new IndexOutOfRangeException();
                return current.BoxedItem(index);
            }

            public override bool Equals(object? other) => Equal(other, null);
            internal bool Equal(object? other, TupleComparer? comparer)
            {
                using var scope = new TupleScope(vm);
                if (other is not GuestTuple right || !Matches(Type, right.Type)) return false;
                right = right.Copy();
                for (int i = 0; i < Fields.Length; i++)
                {
                    bool equal = comparer != null ? comparer.Equal(BoxedItem(i), right.BoxedItem(i)) :
                        new GuestKeyComparer(vm, Fields[i]).Equals(GetItem(i), right.GetItem(i));
                    if (!equal) return false;
                }
                return true;
            }

            public int CompareTo(object? other) => Compare(other, null);
            internal int Compare(object? other, TupleComparer? comparer)
            {
                using var scope = new TupleScope(vm);
                if (other == null) return 1;
                if (other is not GuestTuple right || !Matches(Type, right.Type))
                {
                    throw new ArgumentException("Tuple types must match.", "other");
                }
                right = right.Copy();
                for (int i = 0; i < Fields.Length; i++)
                {
                    var order = comparer != null ? comparer.Order(BoxedItem(i), right.BoxedItem(i)) :
                        CompareKeys(vm, Fields[i], GetItem(i), right.GetItem(i));
                    if (order != 0) return order;
                }
                return 0;
            }

            public override int GetHashCode() => Hash(null);
            internal int Hash(TupleComparer? comparer, VmReference? owner = null)
            {
                using var scope = new TupleScope(vm);
                if (Fields.Length == 0) return 0;
                var system = Type.Module.TypeSystem;
                var hashMethod = KeyMethod(system.Object, "GetHashCode", system.Int32);
                int ItemHash(int index) => comparer != null ? comparer.Hash(BoxedItem(index)) :
                    (int?)CallItem(index, hashMethod, owner) ?? 0;
                if (Fields.Length == 1) return ItemHash(0);

                // TRest hashes first. Only the last eight logical entries contribute,
                // and a default eight-tuple can contain a non-tuple Rest.
                int begin = 0, end = Math.Min(7, Fields.Length);
                int? restHash = null;
                if (RestTuple is { } tail)
                {
                    int length = tail.Length;
                    restHash = comparer == null ? (int)CallItem(7, hashMethod, owner)! : tail.Copy().Hash(comparer);
                    if (length >= 8) return restHash.Value;
                    begin = Math.Max(0, length - 1);
                }
                var hash = new HashCode();
                for (int i = begin; i < end; i++) hash.Add(ItemHash(i));
                if (restHash.HasValue) hash.Add(restHash.Value);
                return hash.ToHashCode();
            }

            public override string ToString() => Format(null);

            internal string Format(VmReference? owner)
            {
                using var scope = new TupleScope(vm);
                var text = new StringBuilder("(");
                var system = Type.Module.TypeSystem;
                var stringify = KeyMethod(system.Object, "ToString", system.String);
                var current = this;
                while (true)
                {
                    var tail = current.RestTuple;
                    int count = tail == null ? current.Fields.Length : 7;
                    for (int i = 0; i < count; i++)
                    {
                        vm.Tick();
                        var part = (string?)current.CallItem(i, stringify, owner);
                        bool separator = i + 1 < count || tail != null;
                        CheckLength(checked(text.Length + (part?.Length ?? 0) + (separator ? 2 : 0) + 1));
                        text.Append(part);
                        if (separator) text.Append(", ");
                    }
                    if (tail == null) return text.Append(')').ToString();
                    // The formatting contract invokes ToStringEnd through a box of Rest.
                    var receiver = owner == null ? current : (GuestTuple)owner.Value!;
                    current = receiver.RestTuple!.Copy();
                    owner = null;
                }
            }
        }

        private static bool TryValueTupleMember(ManagedVm vm, MethodReference site, GuestTuple tuple, VmReference? receiver,
            object?[] args, out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site is MethodSpecification || site.HasGenericParameters ||
                site.CallingConvention != MethodCallingConvention.Default) return false;

            var owner = site.DeclaringType;
            bool self = Matches(tuple.Type, owner);
            bool objectMember = self || CapabilityType(owner, "System.Object") || CapabilityType(owner, "System.ValueType");
            switch (site.FullName)
            {
                case "System.Int32 System.Runtime.CompilerServices.ITuple::get_Length()": result = tuple.Length; return true;
                case "System.Object System.Runtime.CompilerServices.ITuple::get_Item(System.Int32)": result = tuple.Indexed((int)args[0]!); return true;
                case "System.Int32 System.IComparable::CompareTo(System.Object)": result = tuple.CompareTo(args[0]); return true;
                case "System.Boolean System.Collections.IStructuralEquatable::Equals(System.Object,System.Collections.IEqualityComparer)":
                    result = tuple.Equal(args[0], new(vm, tuple.Type, args[1], true)); return true;
                case "System.Int32 System.Collections.IStructuralEquatable::GetHashCode(System.Collections.IEqualityComparer)":
                    result = tuple.Hash(new(vm, tuple.Type, args[0], true)); return true;
                case "System.Int32 System.Collections.IStructuralComparable::CompareTo(System.Object,System.Collections.IComparer)":
                    result = tuple.Compare(args[0], new(vm, tuple.Type, args[1], true)); return true;
            }
            if (site.Parameters.Count == 1)
            {
                var parameter = site.Parameters[0].ParameterType;
                bool typed = Matches(parameter, tuple.Type);
                if (site.Name == "Equals" && CapabilityType(site.ReturnType, "System.Boolean") &&
                    (objectMember && CapabilityType(parameter, "System.Object") ||
                     typed && (self || IsFrameworkGeneric(owner, "System.IEquatable`1", tuple.Type))))
                {
                    result = tuple.Equals(args[0]); return true;
                }
                if (typed && site.Name == "CompareTo" && CapabilityType(site.ReturnType, "System.Int32") &&
                    (self || IsFrameworkGeneric(owner, "System.IComparable`1", tuple.Type)))
                {
                    result = tuple.CompareTo(args[0]); return true;
                }
            }
            if (!objectMember || args.Length != 0) return false;
            if (site.Name == "GetHashCode" && CapabilityType(site.ReturnType, "System.Int32")) { result = tuple.Hash(null, receiver); return true; }
            if (site.Name == "ToString" && CapabilityType(site.ReturnType, "System.String")) { result = tuple.Format(receiver); return true; }
            return false;
        }
    }
}
