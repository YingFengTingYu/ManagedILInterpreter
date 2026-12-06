using System.Collections;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal int TupleOperationDepth;
        internal object? TupleStructuralEquality, TupleStructuralOrdering;
    }

    internal static partial class ManagedBcl
    {
        private const string StructuralEquatable = "System.Collections.IStructuralEquatable";
        private const string StructuralComparable = "System.Collections.IStructuralComparable";
        private const string PublicTuple = "System.Runtime.CompilerServices.ITuple";

        // An object-typed element can contain another tuple without increasing the closed generic type depth.
        private readonly struct TupleScope : IDisposable
        {
            private readonly ManagedVm vm;
            internal TupleScope(ManagedVm vm)
            {
                vm.Tick();
                if (vm.TupleOperationDepth >= 96)
                {
                    throw new VmLimitException("Nested tuple operations exceed the mod call depth.");
                }

                this.vm = vm;
                vm.TupleOperationDepth++;
            }
            public void Dispose() => vm.TupleOperationDepth--;
        }

        internal static bool IsReferenceTuple(TypeReference type) =>
            type is GenericInstanceType { GenericArguments.Count: >= 1 and <= 8 } tuple &&
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) &&
            tuple.ElementType.Namespace == "System" && tuple.ElementType.Name == "Tuple`" + tuple.GenericArguments.Count;

        private sealed class ReferenceTuple : IFrameworkValue, IComparable
        {
            private readonly ManagedVm vm;
            private readonly GenericInstanceType type;
            private readonly object?[] items;
            private readonly ReferenceTuple? rest;
            private readonly int? fixedLength;
            public TypeReference Type => type;
            internal int Length
            {
                get
                {
                    if (fixedLength is { } count)
                    {
                        return count;
                    }

                    using var scope = new TupleScope(vm);
                    return unchecked(7 + RestLength());
                }
            }

            internal ReferenceTuple(ManagedVm vm, GenericInstanceType type, object?[] values)
            {
                this.vm = vm;
                this.type = type;
                if (values.Length == 8)
                {
                    rest = Payload(values[7]) ?? throw new ArgumentException("The last element of an eight-element tuple must be a Tuple.");
                }

                fixedLength = rest == null ? values.Length : values[7] is GuestObject ? null : 7 + rest.fixedLength;
                if (fixedLength is { } count)
                {
                    CheckLength(count);
                }

                items = values.Select((value, i) => CopyElement(vm, type.GenericArguments[i], value)).ToArray();
            }

            internal static ReferenceTuple? Payload(object? obj) => (obj is GuestObject guest ? guest.FrameworkBase : obj) as ReferenceTuple;
            internal object? Read(int index) => CopyElement(vm, type.GenericArguments[index], items[index]);

            internal object? Indexed(int index)
            {
                var current = this;
                while (current.rest != null && (uint)index >= 7u)
                {
                    vm.Tick();
                    index = unchecked(index - 7);
                    if (current.items[7] is GuestObject derived)
                    {
                        return current.CallTailInterface(derived, "get_Item", current.type.Module.TypeSystem.Object, [index]);
                    }

                    current = current.rest;
                }
                if ((uint)index >= (uint)current.items.Length)
                {
                    throw new IndexOutOfRangeException();
                }

                return vm.Box(current.items[index], current.type.GenericArguments[index]);
            }

            // A Tuple subclass can reimplement public ITuple.Length and its indexer.
            // Formatting and hashing the tail itself use the privately implemented tuple contract.
            private int RestLength() => items[7] is GuestObject derived
                ? (int)CallTailInterface(derived, "get_Length", type.Module.TypeSystem.Int32, [])! : rest!.Length;

            private object? CallTailInterface(GuestObject guest, string name, TypeReference returns, object?[] args)
            {
                var ts = type.Module.TypeSystem;
                var contract = new TypeReference("System.Runtime.CompilerServices", "ITuple", type.Module, ts.CoreLibrary);
                return vm.Call(KeyMethod(contract, name, returns, args.Length == 0 ? null : ts.Int32), GenericContext.Empty, guest, args, true);
            }

            public override bool Equals(object? other) => Equal(other, new TupleComparer(vm, type));
            public int CompareTo(object? other) => Compare(other, new TupleComparer(vm, type));
            public override int GetHashCode() => Hash(new TupleComparer(vm, type));

            internal bool Equal(object? other, TupleComparer comparer)
            {
                using var scope = new TupleScope(vm);
                if (Payload(other) is not { } right || !Matches(type, right.type))
                {
                    return false;
                }

                for (int i = 0; i < items.Length; i++)
                {
                    if (!comparer.Equal(Read(i), right.Read(i)))
                    {
                        return false;
                    }
                }

                return true;
            }

            internal int Compare(object? other, TupleComparer comparer)
            {
                using var scope = new TupleScope(vm);
                if (other == null)
                {
                    return 1;
                }

                if (Payload(other) is not { } right || !Matches(type, right.type))
                {
                    throw new ArgumentException("Tuple types must match.", "other");
                }

                for (int i = 0; i < items.Length; i++)
                {
                    int comparison = comparer.Order(Read(i), right.Read(i));
                    if (comparison != 0)
                    {
                        return comparison;
                    }
                }
                return 0;
            }

            internal int Hash(TupleComparer comparer)
            {
                using var scope = new TupleScope(vm);
                // The CLR hashes the final eight logical positions. TRest contributes one
                // recursively combined hash even when it contains several of those positions.
                var current = this;
                int restLength = 0;
                while (current.rest is { } tail)
                {
                    vm.Tick();
                    restLength = current.RestLength();
                    if (restLength < 8)
                    {
                        break;
                    }

                    current = tail;
                }
                if (current.rest != null && restLength < 1)
                {
                    return -1;
                }

                Span<int> hashes = stackalloc int[8];
                int count = 0;
                int skip = current.rest == null ? 0 : restLength - 1;
                int end = current.rest == null ? current.items.Length : 7;
                for (int i = skip; i < end; i++)
                {
                    hashes[count++] = comparer.Hash(current.Read(i));
                }

                if (current.rest != null)
                {
                    hashes[count++] = current.rest.Hash(comparer);
                }

                return Combine(hashes[..count]);
            }

            private static int Combine(ReadOnlySpan<int> hashes)
            {
                if (hashes.Length == 1)
                {
                    return hashes[0];
                }

                int pivot = hashes.Length > 4 ? 4 : hashes.Length > 2 ? 2 : 1;
                int x = Combine(hashes[..pivot]), y = Combine(hashes[pivot..]);
                return unchecked(((x << 5) + x) ^ y);
            }

            public override string ToString()
            {
                using var scope = new TupleScope(vm);
                var text = new StringBuilder("(");
                var ts = type.Module.TypeSystem;
                var stringify = KeyMethod(ts.Object, "ToString", ts.String);
                var current = this;
                for (int offset = 0; ; offset += 7)
                {
                    int count = current.rest == null ? current.items.Length : 7;
                    for (int i = 0; i < count; i++)
                    {
                        vm.Tick();
                        var value = current.Read(i);
                        var part = value == null ? null : (string?)vm.Call(stringify, GenericContext.Empty, value, [], true);
                        bool separator = offset != 0 || i != 0;
                        CheckLength(checked(text.Length + (part?.Length ?? 0) + (separator ? 2 : 0) + 1));
                        if (separator)
                        {
                            text.Append(", ");
                        }

                        text.Append(part);
                    }
                    if (current.rest == null)
                    {
                        break;
                    }

                    current = current.rest;
                }
                return text.Append(')').ToString();
            }
        }

        internal sealed class TupleComparer(ManagedVm vm, TypeReference context, object? custom = null, bool supplied = false)
        {
            private readonly TypeSystem ts = context.Module.TypeSystem;
            private readonly GuestKeyComparer? defaults = supplied ? null : new GuestKeyComparer(vm, context.Module.TypeSystem.Object);

            internal bool Equal(object? x, object? y)
            {
                if (defaults != null)
                {
                    return defaults.Equals(x, y);
                }

                return (bool)Call("IEqualityComparer", "Equals", ts.Boolean, [x, y])!;
            }
            internal int Hash(object? x)
            {
                if (defaults != null)
                {
                    return defaults.GetHashCode(x);
                }

                return (int)Call("IEqualityComparer", "GetHashCode", ts.Int32, [x])!;
            }
            internal int Order(object? x, object? y)
            {
                if (!supplied)
                {
                    return CompareKeys(vm, ts.Object, x, y);
                }

                return (int)Call("IComparer", "Compare", ts.Int32, [x, y])!;
            }
            private object? Call(string owner, string member, TypeReference result, object?[] values)
            {
                var contract = new TypeReference("System.Collections", owner, context.Module, ts.CoreLibrary);
                var site = KeyMethod(contract, member, result, ts.Object);
                if (values.Length == 2)
                {
                    site.Parameters.Add(new ParameterDefinition(ts.Object));
                }

                return vm.Call(site, GenericContext.Empty, custom, values, true);
            }
        }

        private sealed class StructuralTupleComparer(ManagedVm vm, TypeReference contract, bool equality) : IFrameworkValue, IEqualityComparer, IComparer
        {
            public TypeReference Type => contract;
            internal bool Equality => equality;
            public new bool Equals(object? x, object? y)
            {
                using var scope = new TupleScope(vm);
                if (x == null || y == null)
                {
                    return x == null && y == null;
                }

                if (x is IStructuralEquatable native)
                {
                    return native.Equals(y, this);
                }

                if (StructuralCall(x, y, StructuralEquatable, "Equals", contract.Module.TypeSystem.Boolean, out var value))
                {
                    return (bool)value!;
                }

                return ObjectKeyEquals(vm, x, y);
            }
            public int GetHashCode(object value)
            {
                using var scope = new TupleScope(vm);
                if (value == null)
                {
                    return 0;
                }

                if (value is IStructuralEquatable native)
                {
                    return native.GetHashCode(this);
                }

                if (StructuralCall(value, null, StructuralEquatable, "GetHashCode", contract.Module.TypeSystem.Int32, out var hash))
                {
                    return (int)hash!;
                }

                return new GuestKeyComparer(vm, contract.Module.TypeSystem.Object).GetHashCode(value);
            }
            public int Compare(object? x, object? y)
            {
                using var scope = new TupleScope(vm);
                if (x == null)
                {
                    return y == null ? 0 : -1;
                }

                if (y == null)
                {
                    return 1;
                }

                if (x is IStructuralComparable native)
                {
                    return native.CompareTo(y, this);
                }

                if (StructuralCall(x, y, StructuralComparable, "CompareTo", contract.Module.TypeSystem.Int32, out var order))
                {
                    return (int)order!;
                }

                return CompareKeys(vm, contract.Module.TypeSystem.Object, x, y);
            }
            private bool StructuralCall(object target, object? other, string owner, string name, TypeReference returns, out object? result)
            {
                result = null;
                var module = contract.Module;
                var type = new TypeReference("System.Collections", owner[(owner.LastIndexOf('.') + 1)..], module, module.TypeSystem.CoreLibrary);
                if (!vm.IsInstance(target, type, GenericContext.Empty))
                {
                    return false;
                }

                var method = new MethodReference(name, returns, type) { HasThis = true };
                if (name != "GetHashCode")
                {
                    method.Parameters.Add(new(module.TypeSystem.Object));
                }

                method.Parameters.Add(new(contract));
                result = vm.Call(method, GenericContext.Empty, target, name == "GetHashCode" ? [this] : [other, this], true);
                return true;
            }
        }

        private static bool TryStructuralTupleComparer(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (site.HasGenericParameters || site is MethodSpecification || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            switch (site.FullName)
            {
                case "System.Collections.IEqualityComparer System.Collections.StructuralComparisons::get_StructuralEqualityComparer()" when !site.HasThis:
                    result = vm.TupleStructuralEquality ??= new StructuralTupleComparer(vm, site.ReturnType, true); return true;
                case "System.Collections.IComparer System.Collections.StructuralComparisons::get_StructuralComparer()" when !site.HasThis:
                    result = vm.TupleStructuralOrdering ??= new StructuralTupleComparer(vm, site.ReturnType, false); return true;
                case "System.Boolean System.Collections.IEqualityComparer::Equals(System.Object,System.Object)" when site.HasThis && target is StructuralTupleComparer { Equality: true } eq:
                    result = eq.Equals(args[0], args[1]); return true;
                case "System.Int32 System.Collections.IEqualityComparer::GetHashCode(System.Object)" when site.HasThis && target is StructuralTupleComparer { Equality: true } hash:
                    result = hash.GetHashCode(args[0]!); return true;
                case "System.Int32 System.Collections.IComparer::Compare(System.Object,System.Object)" when site.HasThis && target is StructuralTupleComparer { Equality: false } order:
                    result = order.Compare(args[0], args[1]); return true;
                case "System.Int32 System.Collections.IComparer::Compare(System.Object,System.Object)" when site.HasThis && target is StringKeys keys && args is [null or string, null or string]:
                    result = keys.Comparer.Compare((string?)args[0], (string?)args[1]); return true;
                default: return false;
            }
        }

        private static bool TryReferenceTuple(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var receiver = ReferenceTuple.Payload(target);
            if (receiver == null && target is not (StructuralTupleComparer or StringKeys) && site.DeclaringType.Name is not ("Tuple" or "StructuralComparisons")
                && !(site.Name == ".ctor" && site.DeclaringType is GenericInstanceType && site.DeclaringType.Name.StartsWith("Tuple`", StringComparison.Ordinal)))
            {
                return false;
            }

            if (site.ExplicitThis || !PackageAssemblies.IsFramework(PackageAssemblies.Scope(site.DeclaringType)))
            {
                return false;
            }

            if (!site.HasThis && site.DeclaringType.FullName == "System.Tuple" && site.Name == "Create" &&
                            site is GenericInstanceMethod factory && factory.GenericArguments.Count == args.Length && IsReferenceTuple(site.ReturnType))
            {
                var output = (GenericInstanceType)site.ReturnType;
                if (output.GenericArguments.Count != args.Length || args.Length != site.Parameters.Count)
                {
                    return false;
                }

                object?[] values = (object?[])args.Clone();
                for (int i = 0; i < args.Length; i++)
                {
                    var slot = output.GenericArguments[i];
                    if (!Matches(site.Parameters[i].ParameterType, factory.GenericArguments[i]))
                    {
                        return false;
                    }

                    if (i == 7)
                    {
                        if (!IsReferenceTuple(slot) || slot is not GenericInstanceType { GenericArguments.Count: 1 } tail ||
                            !Matches(tail.GenericArguments[0], factory.GenericArguments[i]))
                        {
                            return false;
                        }

                        values[i] = new ReferenceTuple(vm, tail, [values[i]]);
                    }
                    else if (!Matches(slot, factory.GenericArguments[i]))
                    {
                        return false;
                    }
                }
                result = new ReferenceTuple(vm, output, values); return true;
            }
            if (TryStructuralTupleComparer(vm, site, target, args, out result))
            {
                return true;
            }

            if (!site.HasThis || site is MethodSpecification || site.HasGenericParameters || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            if (IsReferenceTuple(site.DeclaringType))
            {
                var owner = (GenericInstanceType)site.DeclaringType;
                if (site.Name == ".ctor" && site.ReturnType.MetadataType == MetadataType.Void &&
                    args.Length == owner.GenericArguments.Count && site.Parameters.Select(p => p.ParameterType).Zip(owner.GenericArguments).All(pair => Matches(pair.First, pair.Second)))
                {
                    if (construct)
                    {
                        result = new ReferenceTuple(vm, owner, args);
                    }
                    else if (target is GuestObject derived && vm.IsGuestAssignable(derived.Type, owner))
                    {
                        derived.FrameworkBase = new ReferenceTuple(vm, owner, args);
                    }
                    else
                    {
                        return false;
                    }

                    return true;
                }
                if (receiver == null || !Matches(owner, receiver.Type))
                {
                    return false;
                }

                int index = site.Name switch
                {
                    "get_Item1" => 0,
                    "get_Item2" => 1,
                    "get_Item3" => 2,
                    "get_Item4" => 3,
                    "get_Item5" => 4,
                    "get_Item6" => 5,
                    "get_Item7" => 6,
                    "get_Rest" => 7,
                    _ => -1
                };
                if ((uint)index < (uint)owner.GenericArguments.Count && args.Length == 0 && Matches(owner.GenericArguments[index], site.ReturnType))
                {
                    result = receiver.Read(index); return true;
                }
            }
            if (receiver is not { } tuple)
            {
                return false;
            }

            string contract = OpenName(site.DeclaringType);
            bool objectMember = contract == "System.Object" || IsReferenceTuple(site.DeclaringType);
            switch (site.Name, args)
            {
                case ("Equals", [var other]) when objectMember && site.Parameters[0].ParameterType.MetadataType == MetadataType.Object && site.ReturnType.MetadataType == MetadataType.Boolean:
                    result = tuple.Equals(other); return true;
                case ("ToString", []) when objectMember && site.ReturnType.MetadataType == MetadataType.String: result = tuple.ToString(); return true;
                case ("GetHashCode", []) when objectMember && site.ReturnType.MetadataType == MetadataType.Int32: result = tuple.GetHashCode(); return true;
            }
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
                default: return false;
            }
        }
    }
}
