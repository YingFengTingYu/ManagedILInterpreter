using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal readonly Dictionary<string, ManagedBcl.DefaultKeyComparer> DefaultComparers = new();
    }

    internal static partial class ManagedBcl
    {
        private const string EqualityComparerName = "System.Collections.Generic.EqualityComparer`1";
        private const string ComparerName = "System.Collections.Generic.Comparer`1";
        private const string ComparisonComparerName = "System.Collections.Generic.ComparisonComparer`1";
        private const string ComparerInterfaceName = "System.Collections.Generic.IComparer`1";
        private const string UntypedComparerName = "System.Collections.IComparer";

        private static GenericInstanceType MakeContract(TypeReference element, string ns, string name)
        {
            var module = element.Module;
            var result = new GenericInstanceType(new TypeReference(ns, name, module, module.TypeSystem.CoreLibrary));
            result.GenericArguments.Add(element);
            return result;
        }

        private static MethodReference KeyMethod(TypeReference owner, string name, TypeReference returns, TypeReference? argument = null)
        {
            var method = new MethodReference(name, returns, owner) { HasThis = true };
            if (argument is not null)
            {
                method.Parameters.Add(new ParameterDefinition(argument));
            }

            return method;
        }

        internal sealed class DefaultKeyComparer : IFrameworkValue
        {
            public TypeReference Type { get; }
            internal TypeReference Interface { get; }
            internal TypeReference Element => ((GenericInstanceType)Interface).GenericArguments[0];
            internal MethodReference? TypedCall { get; }

            internal DefaultKeyComparer(ManagedVm vm, TypeReference element, bool equality)
            {
                Type = MakeContract(element, "System.Collections.Generic", equality ? "EqualityComparer`1" : "Comparer`1");
                Interface = MakeContract(element, "System.Collections.Generic", equality ? "IEqualityComparer`1" : "IComparer`1");
                var underlying = ManagedVm.NullableElement(element) ?? element;
                if (vm.FindGuestType(underlying) is not { IsEnum: false })
                {
                    return;
                }

                var contract = MakeContract(underlying, "System", equality ? "IEquatable`1" : "IComparable`1");
                // CLR selects the generic comparer based on the declared key type,
                // even when a particular key has a more specialized runtime type.
                if (vm.IsGuestAssignable(underlying, contract))
                {
                    TypedCall = KeyMethod(contract, equality ? "Equals" : "CompareTo",
                                        equality ? element.Module.TypeSystem.Boolean : element.Module.TypeSystem.Int32, underlying);
                }
            }

            internal bool Implements(TypeReference contract) => Matches(Interface, contract);
        }

        private sealed class ComparisonKeyComparer(TypeReference element, BclDelegate callback) : IFrameworkValue
        {
            public TypeReference Type { get; } = MakeContract(element, "System.Collections.Generic", "ComparisonComparer`1");
            internal TypeReference Element { get; } = element;

            internal int Compare(ManagedVm vm, object? left, object? right) => (int)InvokeDelegate(vm, callback,
                [CopyElement(vm, Element, left), CopyElement(vm, Element, right)])!;
        }

        private static DefaultKeyComparer GetDefaultComparer(ManagedVm vm, TypeReference element, bool equality)
        {
            var key = (equality ? "E" : "C") + ManagedVm.TypeKey(element);
            if (!vm.DefaultComparers.TryGetValue(key, out var comparer))
            {
                vm.DefaultComparers.Add(key, comparer = new DefaultKeyComparer(vm, element, equality));
            }

            return comparer;
        }

        private sealed class GuestKeyComparer(ManagedVm vm, TypeReference element) : IEqualityComparer<object?>
        {
            private readonly DefaultKeyComparer comparer = GetDefaultComparer(vm, element, equality: true);
            public override bool Equals(object? obj) => obj is GuestKeyComparer other && ReferenceEquals(comparer, other.comparer);
            public override int GetHashCode() => comparer.GetHashCode();

            public new bool Equals(object? left, object? right)
            {
                vm.Tick();
                if (left is null || right is null)
                {
                    return left is null && right is null;
                }

                if (comparer.TypedCall is { } call)
                {
                    return (bool)vm.Call(call, GenericContext.Empty, CopyReceiver(vm, left), [right], true)!;
                }

                return ObjectKeyEquals(vm, element.IsValueType ? CopyReceiver(vm, left) : left, right);
            }

            public int GetHashCode(object? key)
            {
                vm.Tick();
                if (key is not GuestObject obj)
                {
                    return key?.GetHashCode() ?? 0;
                }

                var system = obj.Type.Module.TypeSystem;
                return (int)vm.Call(KeyMethod(system.Object, "GetHashCode", system.Int32), GenericContext.Empty, element.IsValueType ? CopyReceiver(vm, obj) : obj, [], true)!;
            }
        }

        private static object CopyReceiver(ManagedVm vm, object receiver) =>
            receiver is GuestObject { IsStruct: true } ? vm.Copy(receiver)! : receiver;

        private static bool ObjectKeyEquals(ManagedVm vm, object? left, object? right)
        {
            if (left is not GuestObject obj || right is null)
            {
                return Equals(left, right);
            }

            var system = obj.Type.Module.TypeSystem;
            return (bool)vm.Call(KeyMethod(system.Object, "Equals", system.Boolean, system.Object),
                GenericContext.Empty, left, [right], true)!;
        }

        // These two routines implement the base Object/ValueType member after virtual dispatch.
        private static bool FallbackEquals(ManagedVm vm, object? left, object? right)
        {
            if (left is not GuestObject { IsStruct: true } a)
            {
                return Equals(left, right);
            }

            if (right is not GuestObject b || !Matches(a.Type, b.Type))
            {
                return false;
            }

            var context = GenericContext.For(a.Type);
            foreach (var field in vm.FindGuestType(a.Type)!.Fields)
            {
                if (!field.IsStatic && !ObjectKeyEquals(vm, vm.ReadField(field, context, a), vm.ReadField(field, context, b)))
                {
                    return false;
                }
            }
            return true;
        }

        private static int FallbackHash(ManagedVm vm, object value)
        {
            if (value is not GuestObject { IsStruct: true } guest)
            {
                return value.GetHashCode();
            }

            var hash = new HashCode();
            var context = GenericContext.For(guest.Type);
            var comparer = new GuestKeyComparer(vm, guest.Type.Module.TypeSystem.Object);
            foreach (var field in vm.FindGuestType(guest.Type)!.Fields)
            {
                if (!field.IsStatic)
                {
                    hash.Add(comparer.GetHashCode(vm.ReadField(field, context, guest)));
                }
            }
            return hash.ToHashCode();
        }

        private static int CompareKeys(ManagedVm vm, TypeReference type, object? left, object? right)
        {
            if (left is null)
            {
                return right is null ? 0 : -1;
            }

            if (right is null)
            {
                return 1;
            }

            if (left is GuestEnum first && right is GuestEnum second && Matches(first.Type, second.Type))
            {
                return ((IComparable)first.Value).CompareTo(second.Value);
            }

            if (left is GuestEnum)
            {
                throw new ArgumentException("Enum types must match.");
            }

            if (vm.Profile.InvariantGlobalization && left is string aText && right is string bText)
            {
                return string.CompareOrdinal(aText, bText);
            }

            if (left is not GuestObject && right is not GuestObject)
            {
                return System.Collections.Comparer.Default.Compare(left, right);
            }

            if (GetDefaultComparer(vm, type, equality: false).TypedCall is { } typed)
            {
                return (int)vm.Call(typed, GenericContext.Empty, CopyReceiver(vm, left), [right], true)!;
            }

            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            var module = type.Module;
            var comparable = new TypeReference("System", "IComparable", module, module.TypeSystem.CoreLibrary);
            var compare = KeyMethod(comparable, "CompareTo", module.TypeSystem.Int32, module.TypeSystem.Object);
            if (left is IComparable a)
            {
                return a.CompareTo(right);
            }

            if (vm.IsInstance(left, comparable, GenericContext.Empty))
            {
                return (int)vm.Call(compare, GenericContext.Empty, left, [right], true)!;
            }

            if (right is IComparable b)
            {
                return -b.CompareTo(left);
            }

            if (vm.IsInstance(right, comparable, GenericContext.Empty))
            {
                return -(int)vm.Call(compare, GenericContext.Empty, right, [left], true)!;
            }

            throw new ArgumentException("At least one object must implement IComparable.");
        }

        private static bool TryComparer(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method.DeclaringType.FullName == "System.HashCode" && !method.HasThis && method.Name == "Combine" &&
                method is GenericInstanceMethod combined && args.Length is >= 1 and <= 8 &&
                combined.GenericArguments.Count == args.Length && method.ReturnType.MetadataType == MetadataType.Int32)
            {
                var hash = new HashCode();
                for (int i = 0; i < args.Length; i++)
                {
                    var component = combined.GenericArguments[i];
                    if (!Matches(method.Parameters[i].ParameterType, component))
                    {
                        return false;
                    }

                    hash.Add(new GuestKeyComparer(vm, component).GetHashCode(args[i]));
                }
                result = hash.ToHashCode();
                return true;
            }

            if (method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default &&
                !method.HasGenericParameters && CapabilityType(method.DeclaringType, UntypedComparerName, "System.Collections.NonGeneric") &&
                method.Name == "Compare" && CapabilityType(method.ReturnType, "System.Int32") &&
                method.Parameters is [var left, var right] && CapabilityType(left.ParameterType, "System.Object") &&
                CapabilityType(right.ParameterType, "System.Object") &&
                (target is ComparisonKeyComparer || target is DefaultKeyComparer defaultOrder && OpenName(defaultOrder.Type) == ComparerName))
            {
                var element = target is ComparisonKeyComparer comparison ? comparison.Element : ((DefaultKeyComparer)target).Element;
                if (args[0] is null)
                {
                    result = args[1] is null ? 0 : -1;
                    return true;
                }
                if (args[1] is null)
                {
                    result = 1;
                    return true;
                }
                if (!vm.IsInstance(args[0], element, GenericContext.Empty) || !vm.IsInstance(args[1], element, GenericContext.Empty))
                {
                    throw new ArgumentException("Type of argument is not compatible with the generic comparer.");
                }
                result = target is ComparisonKeyComparer order ? order.Compare(vm, args[0], args[1]) :
                    CompareKeys(vm, element, args[0], args[1]);
                return true;
            }

            if (method.DeclaringType is not GenericInstanceType { GenericArguments.Count: 1 } owner)
            {
                return false;
            }

            var name = OpenName(owner);
            var type = owner.GenericArguments[0];
            if (name is EqualityComparerName or ComparerName && !method.HasThis && method.Name == "get_Default" &&
                args.Length == 0 && Matches(method.ReturnType, owner))
            {
                result = GetDefaultComparer(vm, type, name == EqualityComparerName);
                return true;
            }
            if (name == ComparerName && IsFrameworkGeneric(owner, ComparerName, type) && !method.HasThis && !method.ExplicitThis &&
                method.CallingConvention == MethodCallingConvention.Default && !method.HasGenericParameters && method.Name == "Create" &&
                Matches(method.ReturnType, owner) && method.Parameters is [var comparisonParameter] &&
                IsFrameworkGeneric(comparisonParameter.ParameterType, "System.Comparison`1", type))
            {
                ArgumentNullException.ThrowIfNull(args[0], "comparison");
                if (args[0] is not BclDelegate callback || !vm.IsGuestAssignable(callback.Type, comparisonParameter.ParameterType))
                {
                    throw new VmFaultException("Invalid delegate passed to Comparer<T>.Create.");
                }
                result = new ComparisonKeyComparer(type, callback);
                return true;
            }
            if (target is ComparisonKeyComparer created && method.HasThis && !method.ExplicitThis &&
                method.CallingConvention == MethodCallingConvention.Default && !method.HasGenericParameters &&
                name is ComparerName or ComparerInterfaceName or ComparisonComparerName && IsFrameworkGeneric(owner, name, type) &&
                vm.IsGuestAssignable(created.Type, owner) && method.Name == "Compare" && CapabilityType(method.ReturnType, "System.Int32") &&
                method.Parameters is [var first, var second] && Matches(first.ParameterType, type) && Matches(second.ParameterType, type))
            {
                result = created.Compare(vm, args[0], args[1]);
                return true;
            }
            if (!method.HasThis || target is not DefaultKeyComparer descriptor ||
                !(Matches(owner, descriptor.Type) || vm.IsGuestAssignable(descriptor.Interface, owner)))
            {
                return false;
            }

            if (!method.Parameters.All(p => Matches(p.ParameterType, type)))
            {
                return false;
            }
            // A contravariant projection keeps the comparer semantics of its original T.
            type = descriptor.Element;

            switch (name, method.Name, args.Length, method.ReturnType.MetadataType)
            {
                case (ComparerName or ComparerInterfaceName, "Compare", 2, MetadataType.Int32):
                    result = CompareKeys(vm, type, args[0], args[1]); return true;
                case (EqualityComparerName or "System.Collections.Generic.IEqualityComparer`1", "Equals", 2, MetadataType.Boolean):
                    result = new GuestKeyComparer(vm, type).Equals(args[0], args[1]); return true;
                case (EqualityComparerName or "System.Collections.Generic.IEqualityComparer`1", "GetHashCode", 1, MetadataType.Int32):
                    result = new GuestKeyComparer(vm, type).GetHashCode(args[0]); return true;
                default: return false;
            }
        }
    }
}
