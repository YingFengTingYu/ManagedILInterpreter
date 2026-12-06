using System.Collections;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal readonly Dictionary<string, object> EmptyReadOnlyCollections = [];
        internal readonly Dictionary<string, object> EmptyArrayCursors = [];
    }

    internal static partial class ManagedBcl
    {
        private const string ReadOnlyViewName = "System.Collections.ObjectModel.ReadOnlyCollection`1";
        private const string ReadOnlyFactoryName = "System.Collections.ObjectModel.ReadOnlyCollection";
        private const string GenericListInterface = "System.Collections.Generic.IList`1";
        private const string ReadOnlyListInterface = "System.Collections.Generic.IReadOnlyList`1";
        private const string UntypedListInterface = "System.Collections.IList";
        private const string UntypedCollectionInterface = "System.Collections.ICollection";
        private const string UntypedEnumerableInterface = "System.Collections.IEnumerable";
        private const string UntypedEnumeratorInterface = "System.Collections.IEnumerator";

        private sealed class ReadOnlyView(GenericInstanceType type, object backing) : IFrameworkValue
        {
            public TypeReference Type => type;
            public TypeReference Element => type.GenericArguments[0];
            public object Backing => backing;
        }

        private sealed class ReadOnlyCursor(TypeReference type, TypeReference element, IEnumerator cursor) : IFrameworkValue
        {
            public TypeReference Type => type;
            public IEnumerator Cursor => cursor;

            public object? Current(ManagedVm vm, bool untyped)
            {
                if (!untyped && cursor is IEnumerator<object?> listCursor)
                {
                    return CopyElement(vm, element, listCursor.Current ?? vm.Default(element, GenericContext.Empty));
                }

                return ReadOnlyValue(vm, element, cursor.Current, untyped);
            }
        }

        internal static object ReadOnlySnapshot(ManagedVm vm, TypeReference collectionType, object?[] values) =>
            ReadOnlySnapshot(vm, (GenericInstanceType)collectionType, values.Length, i => values[i]);

        private static ReadOnlyView ReadOnlySnapshot(ManagedVm vm, GenericInstanceType type, int length, Func<int, object?> read)
        {
            var element = type.GenericArguments[0];
            var snapshot = vm.NewArray(element, GenericContext.Empty, length);
            for (int i = 0; i < length; i++)
            {
                vm.Tick();
                snapshot.SetValue(CopyElement(vm, element, read(i)), i);
            }
            return new ReadOnlyView(type, snapshot);
        }

        private static object EmptyReadOnlyView(ManagedVm vm, GenericInstanceType type)
        {
            string key = ManagedVm.TypeKey(type);
            if (!vm.EmptyReadOnlyCollections.TryGetValue(key, out var view))
            {
                CheckLength(vm.EmptyReadOnlyCollections.Count + 1);
                vm.EmptyReadOnlyCollections.Add(key, view = ReadOnlySnapshot(vm, type, []));
            }
            return view;
        }

        private static bool TryReadOnlyCollectionFactory(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } factory || method.HasThis ||
                method.ExplicitThis || method.Parameters.Count != 1 ||
                !IsFrameworkGeneric(method.ReturnType, ReadOnlyViewName, factory.GenericArguments[0]))
            {
                return false;
            }

            var type = (GenericInstanceType)method.ReturnType;
            var element = factory.GenericArguments[0];
            var parameter = method.Parameters[0].ParameterType;
            switch (method.DeclaringType.FullName, method.Name)
            {
                case ("System.Array", "AsReadOnly") when parameter is ArrayType { IsVector: true } vector && Matches(vector.ElementType, element):
                    var array = (Array?)args[0] ?? throw new ArgumentNullException("array");
                    result = array.Length == 0 ? EmptyReadOnlyView(vm, type) : new ReadOnlyView(type, array);
                    return true;
                case (ReadOnlyFactoryName, "CreateCollection") when IsFrameworkGeneric(parameter, ReadOnlySpanName, element) &&
                    args[0] is BclSpan span && Matches(span.Type, parameter):
                    result = span.Length == 0 ? EmptyReadOnlyView(vm, type) :
                        ReadOnlySnapshot(vm, type, span.Length, i => span.Address(vm, i).Value);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryReadOnlyCollection(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (method.ExplicitThis || method.HasGenericParameters || method.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            string owner = OpenName(method.DeclaringType);
            var returns = method.ReturnType;
            var parameters = method.Parameters;
            if (owner == ReadOnlyViewName && method.DeclaringType is GenericInstanceType { GenericArguments.Count: 1 } type)
            {
                if (!method.HasThis && method.Name == "get_Empty" && parameters.Count == 0 && Matches(type, returns))
                {
                    result = EmptyReadOnlyView(vm, type); return true;
                }
                if (method.HasThis && method.Name == ".ctor" && returns.MetadataType == MetadataType.Void &&
                    parameters.Count == 1 && IsFrameworkGeneric(parameters[0].ParameterType, GenericListInterface, type.GenericArguments[0]) &&
                    (construct || target is GuestObject derived && vm.IsGuestAssignable(derived.Type, type)))
                {
                    var backing = args[0] ?? throw new ArgumentNullException("list");
                    if (!vm.IsInstance(backing, parameters[0].ParameterType, GenericContext.Empty))
                    {
                        throw new InvalidCastException();
                    }

                    var view = new ReadOnlyView(type, backing);
                    if (construct)
                    {
                        result = view;
                    }
                    else
                    {
                        ((GuestObject)target!).FrameworkBase = view;
                    }
                    return true;
                }
            }
            if (!method.HasThis)
            {
                return false;
            }

            var storage = target is GuestObject guest ? guest.FrameworkBase : target;
            if (storage is BclList { Type: GenericInstanceType listType } && owner == ListName &&
                method.Name == "AsReadOnly" && parameters.Count == 0 && Matches(listType, method.DeclaringType) &&
                IsFrameworkGeneric(returns, ReadOnlyViewName, listType.GenericArguments[0]))
            {
                result = new ReadOnlyView((GenericInstanceType)returns, target!); return true;
            }
            if (method.Name == "get_SyncRoot" && parameters.Count == 0 && returns.MetadataType == MetadataType.Object &&
                owner == UntypedCollectionInterface && storage is Array or BclList)
            {
                result = target; return true;
            }
            if (storage is ReadOnlyCursor cursor && parameters.Count == 0)
            {
                switch (owner, method.Name)
                {
                    case (UntypedEnumeratorInterface, "MoveNext") when returns.MetadataType == MetadataType.Boolean:
                        result = cursor.Cursor.MoveNext(); return true;
                    case (UntypedEnumeratorInterface, "get_Current") when returns.MetadataType == MetadataType.Object:
                    case (EnumeratorName, "get_Current") when vm.IsGuestAssignable(cursor.Type, method.DeclaringType) &&
                        method.DeclaringType is GenericInstanceType t && Matches(returns, t.GenericArguments[0]):
                        result = cursor.Current(vm, owner == UntypedEnumeratorInterface); return true;
                    case (UntypedEnumeratorInterface, "Reset") when returns.MetadataType == MetadataType.Void:
                        cursor.Cursor.Reset(); return true;
                    case ("System.IDisposable", "Dispose") when returns.MetadataType == MetadataType.Void:
                        (cursor.Cursor as IDisposable)?.Dispose(); return true;
                }
            }

            if (storage is not ReadOnlyView collection || owner is not (ReadOnlyViewName or CollectionName or GenericListInterface or
                ReadOnlyCollectionName or ReadOnlyListInterface or EnumerableName or UntypedListInterface or UntypedCollectionInterface or UntypedEnumerableInterface) ||
                !vm.IsGuestAssignable(collection.Type, method.DeclaringType))
            {
                return false;
            }

            var element = collection.Element;
            var viewElement = method.DeclaringType is GenericInstanceType contract ? contract.GenericArguments[0] : element;
            bool nongeneric = owner == UntypedListInterface;
            switch (method.Name, parameters.Count)
            {
                case ("get_Count", 0) when returns.MetadataType == MetadataType.Int32:
                    result = ReadOnlyCount(vm, collection); return true;
                case ("get_Item", 1) when parameters[0].ParameterType.MetadataType == MetadataType.Int32 &&
                    (nongeneric ? returns.MetadataType == MetadataType.Object : Matches(returns, viewElement)):
                    result = ReadOnlyValue(vm, element, ReadOnlyItem(vm, collection, (int)args[0]!), nongeneric); return true;
                case ("get_Items", 0) when owner == ReadOnlyViewName && IsFrameworkGeneric(returns, GenericListInterface, element):
                    result = collection.Backing; return true;
                case ("get_IsReadOnly", 0) when owner is CollectionName or UntypedListInterface && returns.MetadataType == MetadataType.Boolean:
                case ("get_IsFixedSize", 0) when nongeneric && returns.MetadataType == MetadataType.Boolean:
                    result = true; return true;
                case ("get_IsSynchronized", 0) when owner == UntypedCollectionInterface && returns.MetadataType == MetadataType.Boolean:
                    result = false; return true;
                case ("get_SyncRoot", 0) when owner == UntypedCollectionInterface && returns.MetadataType == MetadataType.Object:
                    result = vm.IsInstance(collection.Backing, method.DeclaringType, GenericContext.Empty)
                        ? vm.Call(method, GenericContext.Empty, collection.Backing, [], true) : target;
                    return true;
                case ("Contains", 1) when returns.MetadataType == MetadataType.Boolean:
                case ("IndexOf", 1) when returns.MetadataType == MetadataType.Int32:
                    if (!(nongeneric ? parameters[0].ParameterType.MetadataType == MetadataType.Object : Matches(parameters[0].ParameterType, element)))
                    {
                        return false;
                    }

                    bool contains = method.Name == "Contains";
                    var item = args[0];
                    if (nongeneric && !(item == null ? !element.IsValueType || ManagedVm.NullableElement(element) != null :
                        vm.IsInstance(item, element, GenericContext.Empty)))
                    {
                        result = contains ? (object)false : -1; return true;
                    }

                    if (nongeneric)
                    {
                        item = vm.ConvertValue(item, element, GenericContext.Empty);
                    }
                    result = ReadOnlySearch(vm, collection, method.Name, item, contains); return true;
                case ("CopyTo", 2) when returns.MetadataType == MetadataType.Void && parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                    (owner == UntypedCollectionInterface && parameters[0].ParameterType.FullName == "System.Array" ||
                    parameters[0].ParameterType is ArrayType { IsVector: true } vector && Matches(vector.ElementType, element)):
                    CopyReadOnly(vm, collection, args[0], (int)args[1]!, owner == UntypedCollectionInterface); return true;
                case ("GetEnumerator", 0) when owner == UntypedEnumerableInterface && returns.FullName == UntypedEnumeratorInterface ||
                    owner is ReadOnlyViewName or EnumerableName && IsFrameworkGeneric(returns, EnumeratorName, viewElement):
                    result = ReadOnlyEnumerator(vm, collection, owner == UntypedEnumerableInterface); return true;
                case ("set_Item" or "Insert", 2) or ("RemoveAt", 1) when owner is GenericListInterface or UntypedListInterface:
                case ("Add" or "Remove", 1) or ("Clear", 0) when owner is CollectionName or UntypedListInterface:
                    throw new NotSupportedException("Collection is read-only.");
                default: return false;
            }
        }

        private static object? ReadOnlyValue(ManagedVm vm, TypeReference element, object? item, bool boxed)
        {
            var value = CopyElement(vm, element, item);
            return boxed ? BoxBoundEnum(value, ManagedVm.NullableElement(element) ?? element) : value;
        }

        private static int ReadOnlyCount(ManagedVm vm, ReadOnlyView view) => view.Backing switch
        {
            BclList list => list.Items.Count,
            Array array => array.Length,
            _ => (int)ReadOnlyBackingCall(vm, view, "ICollection`1", "get_Count", view.Element.Module.TypeSystem.Int32, [])!
        };

        private static object? ReadOnlyItem(ManagedVm vm, ReadOnlyView view, int index) => view.Backing switch
        {
            BclList list => list.Items[index],
            Array array when (uint)index < (uint)array.Length => array.GetValue(index),
            Array => throw new ArgumentOutOfRangeException(nameof(index)),
            _ => ReadOnlyBackingCall(vm, view, "IList`1", "get_Item", view.Element, [index], view.Element.Module.TypeSystem.Int32)
        };

        private static object? ReadOnlyBackingCall(ManagedVm vm, ReadOnlyView view, string contract, string name,
            TypeReference returns, object?[] args, params TypeReference[] parameters)
        {
            var method = KeyMethod(MakeContract(view.Element, "System.Collections.Generic", contract), name, returns);
            foreach (var parameter in parameters)
            {
                method.Parameters.Add(new ParameterDefinition(parameter));
            }

            return vm.Call(method, GenericContext.Empty, view.Backing, args, true);
        }

        private static object ReadOnlySearch(ManagedVm vm, ReadOnlyView view, string name, object? item, bool contains)
        {
            var element = view.Element;
            if (view.Backing is not (Array or BclList))
            {
                return ReadOnlyBackingCall(vm, view, contains ? "ICollection`1" : "IList`1", name,
                    contains ? element.Module.TypeSystem.Boolean : element.Module.TypeSystem.Int32, [item], element)!;
            }

            var comparer = view.Backing is BclList ? new GuestKeyComparer(vm, element) : null;
            int count = ReadOnlyCount(vm, view);
            for (int i = 0; i < count; i++)
            {
                vm.Tick();
                var candidate = ReadOnlyItem(vm, view, i);
                if (comparer?.Equals(candidate, item) ?? ObjectKeyEquals(vm, candidate, item))
                {
                    return contains ? (object)true : i;
                }
            }
            return contains ? (object)false : -1;
        }

        private static object EmptyArrayEnumerator(ManagedVm vm, TypeReference element)
        {
            string key = ManagedVm.TypeKey(element);
            if (!vm.EmptyArrayCursors.TryGetValue(key, out var empty))
            {
                CheckLength(vm.EmptyArrayCursors.Count + 1);
                var definition = Catalog.Value.FindExported("System.Private.CoreLib", "System.SZGenericArrayEnumerator`1")
                    ?? throw new VmFaultException("Missing the framework empty array enumerator type.");
                var type = new GenericInstanceType(definition);
                type.GenericArguments.Add(element);
                vm.EmptyArrayCursors.Add(key, empty = new ReadOnlyCursor(type, element, Array.Empty<object?>().GetEnumerator()));
            }
            return empty;
        }

        private static object? ReadOnlyEnumerator(ManagedVm vm, ReadOnlyView view, bool untyped)
        {
            var element = view.Element;
            var module = element.Module;
            var type = MakeContract(element, "System.Collections.Generic", "IEnumerator`1");
            if (!untyped && ReadOnlyCount(vm, view) == 0 || view.Backing is BclList { Items.Count: 0 })
            {
                return EmptyArrayEnumerator(vm, element);
            }

            if (view.Backing is BclList list)
            {
                return new ReadOnlyCursor(type, element, list.Items.GetEnumerator());
            }

            var untypedEnumerator = new TypeReference("System.Collections", "IEnumerator", module, module.TypeSystem.CoreLibrary);
            if (view.Backing is Array array)
            {
                return new ReadOnlyCursor(untyped ? untypedEnumerator : type, element, array.GetEnumerator());
            }
            if (!untyped)
            {
                return ReadOnlyBackingCall(vm, view, "IEnumerable`1", "GetEnumerator", type, []);
            }

            var enumerable = new TypeReference("System.Collections", "IEnumerable", module, module.TypeSystem.CoreLibrary);
            return vm.Call(KeyMethod(enumerable, "GetEnumerator", untypedEnumerator), GenericContext.Empty, view.Backing, [], true);
        }

        private static void CopyReadOnly(ManagedVm vm, ReadOnlyView view, object? destination, int index, bool untyped)
        {
            var element = view.Element;
            var destinationElement = destination is Array data ? vm.ArrayElementType(data) : null;
            bool genericDestination = destinationElement != null &&
                vm.IsGuestAssignable(new ArrayType(destinationElement), new ArrayType(element));
            if (untyped)
            {
                ArgumentNullException.ThrowIfNull(destination, "array");
                if (destination is not Array array || array.Rank != 1 || array.GetLowerBound(0) != 0)
                {
                    throw new ArgumentException("Expected a zero-based vector.", "array");
                }

                ArgumentOutOfRangeException.ThrowIfNegative(index);
                if (ReadOnlyCount(vm, view) > array.Length - index)
                {
                    throw new ArgumentException("The destination array has insufficient space.");
                }

                if (!genericDestination && (destinationElement == null || destinationElement.IsValueType ||
                    !vm.IsGuestAssignable(element, destinationElement) && !vm.IsGuestAssignable(destinationElement, element)))
                {
                    throw new ArgumentException("Incompatible destination array type.", "array");
                }
            }

            if (view.Backing is not (BclList or Array) && (!untyped || genericDestination))
            {
                var system = element.Module.TypeSystem;
                ReadOnlyBackingCall(vm, view, "ICollection`1", "CopyTo", system.Void, [destination, index], new ArrayType(element), system.Int32);
                return;
            }

            var target = (Array?)destination ?? throw new ArgumentNullException("array");
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            int count = ReadOnlyCount(vm, view);
            if (count > target.Length - index)
            {
                throw new ArgumentException("The destination array has insufficient space.");
            }

            if (view.Backing is Array source && genericDestination)
            {
                CopyArray(vm, source, 0, target, index, count);
                return;
            }

            for (int i = 0; i < count; i++)
            {
                vm.Tick();
                var value = ReadOnlyValue(vm, element, ReadOnlyItem(vm, view, i), !genericDestination);
                if (value is not null && destinationElement != null && !Matches(element, destinationElement) &&
                    !vm.IsInstance(value, destinationElement, GenericContext.Empty))
                {
                    if (untyped && !genericDestination)
                    {
                        throw new ArgumentException("Incompatible destination array type.", "array");
                    }
                    throw new ArrayTypeMismatchException();
                }
                target.SetValue(value, index + i);
            }
        }
    }
}
