using System.Collections;
using Mono.Cecil;
#if NETSTANDARD2_0
using GuestSetStorage = ManagedILInterpreter.PortableGuestSet<object?>;
#else
using GuestSetStorage = System.Collections.Generic.HashSet<object?>;
#endif

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string SetName = "System.Collections.Generic.HashSet`1";
        private const string SetIteratorName = SetName + "/Enumerator";
        private const string SetInterface = "System.Collections.Generic.ISet`1";
        private const string ReadOnlySetInterface = "System.Collections.Generic.IReadOnlySet`1";
        private const string CollectionName = "System.Collections.Generic.ICollection`1";
        private const string ReadOnlyCollectionName = "System.Collections.Generic.IReadOnlyCollection`1";
        private const string EqualityInterface = "System.Collections.Generic.IEqualityComparer`1";

        private sealed record BclSet(GenericInstanceType SetType, GuestSetStorage Items, object? Comparer) : IFrameworkValue
        {
            public TypeReference Type => SetType;
            public TypeReference Element => SetType.GenericArguments[0];
        }

        // Keep the storage struct cursor. It retains the current value and tracks the
        // platform's versioning rules (successful adds invalidate it, removes do not).
        private sealed class BclSetCursor(TypeReference type, BclSet set, bool emptyInterface) : IFrameworkValue
        {
            private GuestSetStorage.Enumerator cursor = set.Items.GetEnumerator();
            public TypeReference Type => type;
            public TypeReference Element => set.Element;
            public bool MoveNext() => !emptyInterface && cursor.MoveNext();
            public object? Current(ManagedVm vm, bool nongeneric)
            {
                var value = nongeneric ? ((IEnumerator)cursor).Current : cursor.Current;
                return value is null ? vm.Default(Element, GenericContext.Empty) : CopyElement(vm, Element, value);
            }
            public void Reset()
            {
                if (emptyInterface)
                {
                    return;
                }
                IEnumerator boxed = cursor;
                boxed.Reset();
                cursor = (GuestSetStorage.Enumerator)boxed;
            }
            public BclSetCursor Copy() => (BclSetCursor)MemberwiseClone();
        }

        private sealed class CallbackEqualityComparer(ManagedVm vm, TypeReference element, TypeReference contract, object callback)
            : IEqualityComparer<object?>
        {
            private object Callback => callback;
            private readonly MethodReference equals = Method("Equals", element.Module.TypeSystem.Boolean, contract, element, element);
            private readonly MethodReference hash = Method("GetHashCode", element.Module.TypeSystem.Int32, contract, element);
            public new bool Equals(object? x, object? y) => (bool)vm.Call(equals, GenericContext.Empty, callback, [x, y], true)!;
            public int GetHashCode(object? value) => (int)vm.Call(hash, GenericContext.Empty, callback, [value], true)!;
            public override bool Equals(object? obj) => obj is CallbackEqualityComparer other &&
                ObjectKeyEquals(vm, callback, other.Callback);
            public override int GetHashCode() => typeof(CallbackEqualityComparer).GetHashCode();

            private static MethodReference Method(string name, TypeReference result, TypeReference contract, params TypeReference[] parameters)
            {
                var method = new MethodReference(name, result, contract) { HasThis = true };
                foreach (var parameter in parameters)
                {
                    method.Parameters.Add(new ParameterDefinition(parameter));
                }
                return method;
            }
        }

        private static IEqualityComparer<object?> ResolveEqualityComparer(ManagedVm vm, TypeReference element,
            TypeReference comparerInterface, object? comparer)
        {
            if (comparer is null || comparer is DefaultKeyComparer && ReferenceEquals(comparer, GetDefaultComparer(vm, element, equality: true)))
            {
                return new GuestKeyComparer(vm, element);
            }
            if (comparer is StringKeys strings && element.MetadataType == MetadataType.String &&
                IsFrameworkGeneric(comparerInterface, EqualityInterface, element))
            {
                return strings;
            }

            if (!IsFrameworkGeneric(comparerInterface, EqualityInterface, element) || !vm.IsInstance(comparer, comparerInterface, GenericContext.Empty))
            {
                throw new InvalidCastException($"Expected {comparerInterface.FullName}.");
            }
            return new CallbackEqualityComparer(vm, element, comparerInterface, comparer);
        }

        private static bool IsFrameworkGeneric(TypeReference type, string name, TypeReference element) =>
            type is GenericInstanceType { GenericArguments.Count: 1 } generic && OpenName(generic) == name &&
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(generic)) && Matches(generic.GenericArguments[0], element);

        private static bool TrySet(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.HasGenericParameters)
            {
                return false;
            }
            var owner = OpenName(method.DeclaringType);
            var returns = method.ReturnType.MetadataType;
            var p = method.Parameters;
            if (construct && owner == SetName && method.Name == ".ctor" && returns == MetadataType.Void
                && method.DeclaringType is GenericInstanceType setType)
            {
                var element = setType.GenericArguments[0];
                bool fromEnumerable = p.Count > 0 && IsFrameworkGeneric(p[0].ParameterType, EnumerableName, element);
                bool capacity = p.Count > 0 && p[0].ParameterType.MetadataType == MetadataType.Int32;
                bool comparer = p.Count > 0 && IsFrameworkGeneric(p[^1].ParameterType, EqualityInterface, element);
                if (p.Count != (fromEnumerable || capacity ? 1 : 0) + (comparer ? 1 : 0))
                {
                    return false;
                }
                int size = capacity ? (int)args[0]! : 0;
                CheckLength(size);
                var comparerObject = comparer ? args[^1] : null;
                var equality = comparer ? ResolveEqualityComparer(vm, element, p[^1].ParameterType, comparerObject) : new GuestKeyComparer(vm, element);
                var created = new BclSet(setType, new GuestSetStorage(size, equality), comparerObject);
                if (fromEnumerable)
                {
                    PortableHostGuards.ThrowIfNull(args[0], "collection");
                    foreach (var item in LinqSource(vm, p[0].ParameterType, element, args[0]!))
                    {
                        vm.Tick();
                        AddSetItem(vm, created, item);
                    }
                }
                result = created;
                return true;
            }
            if (target is BclSetCursor cursor && args.Length == 0)
            {
                switch (owner, method.Name)
                {
                    case (SetIteratorName or "System.Collections.IEnumerator", "MoveNext") when returns == MetadataType.Boolean:
                        result = cursor.MoveNext(); return true;
                    case (SetIteratorName or EnumeratorName, "get_Current") when Matches(method.ReturnType, cursor.Element) ||
                        owner == EnumeratorName && vm.IsGuestAssignable(cursor.Type, method.DeclaringType):
                        result = cursor.Current(vm, false); return true;
                    case ("System.Collections.IEnumerator", "get_Current") when returns == MetadataType.Object:
                        result = cursor.Current(vm, true); return true;
                    case ("System.Collections.IEnumerator", "Reset") when returns == MetadataType.Void:
                        cursor.Reset(); return true;
                    case (SetIteratorName or "System.IDisposable", "Dispose") when returns == MetadataType.Void:
                        return true;
                }
            }
            if (target is not BclSet set || owner is not (SetName or SetInterface or ReadOnlySetInterface or
                CollectionName or ReadOnlyCollectionName or EnumerableName or "System.Collections.IEnumerable"))
            {
                return false;
            }
            if (owner != "System.Collections.IEnumerable" && !IsFrameworkGeneric(method.DeclaringType, owner, set.Element) &&
                !(owner is EnumerableName or ReadOnlyCollectionName && vm.IsGuestAssignable(set.Type, method.DeclaringType)))
            {
                return false;
            }
            bool mutable = owner is SetName or SetInterface or CollectionName;
            var items = set.Items;
            switch (method.Name, p.Count)
            {
                case ("get_Count", 0) when owner is SetName or CollectionName or ReadOnlyCollectionName && returns == MetadataType.Int32:
                    result = items.Count; return true;
                case ("get_IsReadOnly", 0) when owner == CollectionName && returns == MetadataType.Boolean:
                    result = false; return true;
                case ("get_Comparer", 0) when owner == SetName && IsFrameworkGeneric(method.ReturnType, EqualityInterface, set.Element):
                    result = set.Comparer ?? GetDefaultComparer(vm, set.Element, equality: true); return true;
                case ("CopyTo", >= 1 and <= 3) when (owner == SetName || owner == CollectionName && p.Count == 2) &&
                    returns == MetadataType.Void && p[0].ParameterType is ArrayType { IsVector: true } arrayType &&
                    Matches(arrayType.ElementType, set.Element) && p.Skip(1).All(parameter => parameter.ParameterType.MetadataType == MetadataType.Int32):
                    PortableHostGuards.ThrowIfNull(args[0], "array");
                    var array = (Array)args[0]!;
                    int index = p.Count > 1 ? (int)args[1]! : 0;
                    int count = p.Count > 2 ? (int)args[2]! : items.Count;
                    PortableHostGuards.ThrowIfNegative(index);
                    PortableHostGuards.ThrowIfNegative(count);
                    if (index > array.Length - count)
                    {
                        throw new ArgumentException("The destination array is too small.");
                    }

                    var destination = vm.ArrayElementType(array);
                    foreach (var key in items)
                    {
                        if (count-- == 0)
                        {
                            break;
                        }

                        vm.Tick();
                        if (key is not null && destination is not null && !Matches(destination, set.Element) &&
                            !vm.IsInstance(key, destination, GenericContext.Empty))
                        {
                            throw new ArrayTypeMismatchException();
                        }

                        array.SetValue(CopyElement(vm, set.Element, key), index++);
                    }
                    return true;
                case ("Add", 1) when mutable && Matches(p[0].ParameterType, set.Element) &&
                    returns == (owner == CollectionName ? MetadataType.Void : MetadataType.Boolean):
                    result = AddSetItem(vm, set, args[0]); return true;
                case ("Remove", 1) when owner is SetName or CollectionName && Matches(p[0].ParameterType, set.Element) && returns == MetadataType.Boolean:
                    result = items.Remove(args[0]); return true;
                case ("Contains", 1) when owner is SetName or ReadOnlySetInterface or CollectionName &&
                    Matches(p[0].ParameterType, set.Element) && returns == MetadataType.Boolean:
                    result = items.Contains(args[0]); return true;
                case ("Clear", 0) when owner is SetName or CollectionName && returns == MetadataType.Void:
                    items.Clear(); return true;
                case ("TryGetValue", 2) when owner == SetName && Matches(p[0].ParameterType, set.Element) &&
                    p[1].ParameterType is ByReferenceType address && Matches(address.ElementType, set.Element) && returns == MetadataType.Boolean:
                    var found = items.TryGetValue(args[0], out var actual);
                    ((VmReference)args[1]!).Value = found ? CopyElement(vm, set.Element, actual) : vm.Default(set.Element, GenericContext.Empty);
                    result = found; return true;
                case ("GetEnumerator", 0) when owner == SetName && IsFrameworkGeneric(method.ReturnType, SetIteratorName, set.Element)
                    || owner == EnumerableName && IsFrameworkGeneric(method.ReturnType, EnumeratorName,
                        ((GenericInstanceType)method.DeclaringType).GenericArguments[0])
                    || owner == "System.Collections.IEnumerable" && method.ReturnType.FullName == "System.Collections.IEnumerator":
                    var cursorType = owner == SetName ? method.ReturnType : MakeContract(set.Element, "System.Collections.Generic", "IEnumerator`1");
                    result = new BclSetCursor(cursorType, set, owner != SetName && items.Count == 0); return true;
            }
            if (p.Count != 1 || !IsFrameworkGeneric(p[0].ParameterType, EnumerableName, set.Element) || owner is not (SetName or SetInterface or ReadOnlySetInterface))
            {
                return false;
            }
            // A HashSet supplied as its own operand must retain its shortcut semantics.
            // The iterator wrapper budgets arbitrary sources and copies newly stored structs.
            IEnumerable<object?> Other(bool inserts = false)
            {
                PortableHostGuards.ThrowIfNull(args[0], "other");
                return ReferenceEquals(args[0], set) ? items : Enumerate();

                IEnumerable<object?> Enumerate()
                {
                    foreach (var value in LinqSource(vm, p[0].ParameterType, set.Element, args[0]!))
                    {
                        vm.Tick();
                        if (inserts)
                        {
                            CheckSetSpace(set, value);
                        }
                        yield return inserts ? CopyElement(vm, set.Element, value) : value;
                    }
                }
            }
            switch (method.Name)
            {
                case "UnionWith" when mutable && returns == MetadataType.Void: items.UnionWith(Other(true)); return true;
                case "IntersectWith" when mutable && returns == MetadataType.Void: items.IntersectWith(Other()); return true;
                case "ExceptWith" when mutable && returns == MetadataType.Void: items.ExceptWith(Other()); return true;
                case "SymmetricExceptWith" when mutable && returns == MetadataType.Void: items.SymmetricExceptWith(Other(true)); return true;
                case "IsSubsetOf" when returns == MetadataType.Boolean: result = items.IsSubsetOf(Other()); return true;
                case "IsProperSubsetOf" when returns == MetadataType.Boolean: result = items.IsProperSubsetOf(Other()); return true;
                case "IsSupersetOf" when returns == MetadataType.Boolean: result = items.IsSupersetOf(Other()); return true;
                case "IsProperSupersetOf" when returns == MetadataType.Boolean: result = items.IsProperSupersetOf(Other()); return true;
                case "Overlaps" when returns == MetadataType.Boolean: result = items.Overlaps(Other()); return true;
                case "SetEquals" when returns == MetadataType.Boolean: result = items.SetEquals(Other()); return true;
                default: return false;
            }
        }

        private static bool AddSetItem(ManagedVm vm, BclSet set, object? value)
        {
            CheckSetSpace(set, value);
            return set.Items.Add(CopyElement(vm, set.Element, value));
        }

        private static void CheckSetSpace(BclSet set, object? value)
        {
            if (set.Items.Count == MaxCollectionLength && !set.Items.Contains(value))
            {
                CheckLength(set.Items.Count + 1);
            }
        }
    }
}
