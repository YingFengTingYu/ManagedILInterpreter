using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const int MaxCollectionLength = 1_000_000;

        private static int CollectionCount(ManagedVm vm, GuestObject source, TypeReference contract)
        {
            var count = new MethodReference("get_Count", contract.Module.TypeSystem.Int32, contract) { HasThis = true };
            return (int)vm.Call(count, GenericContext.Empty, source, [], true)!;
        }

        private static Array CopyGuestCollection(ManagedVm vm, GuestObject source, TypeReference contract, TypeReference element, int count)
        {
            var array = vm.NewArray(element, GenericContext.Empty, count);
            if (count == 0)
            {
                return array;
            }

            CopyGuestCollectionTo(vm, source, contract, element, array, 0);
            return array;
        }

        private static void CopyGuestCollectionTo(ManagedVm vm, GuestObject source, TypeReference contract,
            TypeReference element, Array array, int index)
        {
            var types = contract.Module.TypeSystem;
            var copy = new MethodReference("CopyTo", types.Void, contract) { HasThis = true };
            copy.Parameters.Add(new ParameterDefinition(new ArrayType(element)));
            copy.Parameters.Add(new ParameterDefinition(types.Int32));
            vm.Call(copy, GenericContext.Empty, source, [array, index], true);
        }
        private const string ListName = "System.Collections.Generic.List`1";
        private const string DictionaryName = "System.Collections.Generic.Dictionary`2";

        private sealed class BclList(TypeReference type, List<object?>? items = null) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public readonly List<object?> Items = items ?? [];
            public int Version;
        }

        private static void AddListRange(ManagedVm vm, BclList destination, TypeReference element,
            TypeReference enumerable, object source)
        {
            var items = destination.Items;
            if (source is BclList list)
            {
                // Capture Count before appending: source and destination may be the same list.
                int count = list.Items.Count;
                CheckLength(checked(items.Count + count));
                for (int i = 0; i < count; i++)
                {
                    vm.Tick();
                    items.Add(CopyElement(vm, element, list.Items[i]));
                }
                if (count != 0) destination.Version++;
                return;
            }

            if (source is GuestObject guest)
            {
                var collection = MakeContract(element, "System.Collections.Generic", "ICollection`1");
                if (vm.IsInstance(guest, collection, GenericContext.Empty))
                {
                    int count = CollectionCount(vm, guest, collection);
                    if (count <= 0) return;
                    int start = items.Count;
                    int size = checked(start + count);
                    CheckLength(size);
                    int capacity = Math.Min(MaxCollectionLength, items.EnsureCapacity(size));
                    var array = vm.NewArray(element, GenericContext.Empty, capacity);
                    for (int i = 0; i < start; i++)
                    {
                        vm.Tick();
                        array.SetValue(CopyElement(vm, element, items[i]), i);
                    }
                    CopyGuestCollectionTo(vm, guest, collection, element, array, start);
                    for (int i = start; i < size; i++)
                    {
                        vm.Tick();
                        items.Add(CopyElement(vm, element, array.GetValue(i)));
                    }
                    destination.Version++;
                    return;
                }
            }

            foreach (var value in LinqSource(vm, enumerable, element, source))
            {
                vm.Tick();
                CheckLength(items.Count + 1);
                items.Add(CopyElement(vm, element, value));
                destination.Version++;
            }
        }

        private static void InsertListRange(ManagedVm vm, BclList destination, TypeReference element,
            TypeReference enumerable, int index, object source)
        {
            var items = destination.Items;
            if ((uint)index > (uint)items.Count) throw new ArgumentOutOfRangeException(nameof(index));

            var collection = MakeContract(element, "System.Collections.Generic", "ICollection`1");
            bool guestCollection = source is GuestObject guest && vm.IsInstance(guest, collection, GenericContext.Empty);
            int? length = source switch
            {
                Array { Rank: 1 } array when vm.IsInstance(array, collection, GenericContext.Empty) => array.Length,
                BclList list when Matches(list.Type, destination.Type) => list.Items.Count,
                GuestObject guestSource when guestCollection => CollectionCount(vm, guestSource, collection),
                _ => null
            };

            if (length is int count)
            {
                if (count <= 0) return;
                int size = checked(items.Count + count);
                CheckLength(size);
                var copy = new List<object?>(count);
                if (guestCollection)
                {
                    int capacity = Math.Min(MaxCollectionLength, items.EnsureCapacity(size));
                    var backing = vm.NewArray(element, GenericContext.Empty, capacity);
                    for (int i = 0; i < items.Count; i++)
                    {
                        vm.Tick();
                        backing.SetValue(CopyElement(vm, element, items[i]), i < index ? i : i + count);
                    }
                    CopyGuestCollectionTo(vm, (GuestObject)source, collection, element, backing, index);
                    for (int i = index; i < index + count; i++)
                    {
                        vm.Tick();
                        copy.Add(CopyElement(vm, element, backing.GetValue(i)));
                    }
                }
                else
                {
                    foreach (var value in LinqSource(vm, enumerable, element, source))
                    {
                        vm.Tick();
                        copy.Add(CopyElement(vm, element, value));
                    }
                }
                items.InsertRange(index, copy);
                destination.Version++;
                return;
            }

            // Enumeration can fail after inserting some of its values.
            foreach (var value in LinqSource(vm, enumerable, element, source))
            {
                vm.Tick();
                CheckLength(items.Count + 1);
                items.Insert(index++, CopyElement(vm, element, value));
                destination.Version++;
            }
        }

        private sealed class BclDictionary(TypeReference type, IEqualityComparer<object?> equality, object? comparer, int capacity = 0) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public readonly Dictionary<object, object?> Items = new(capacity, equality);
            public object? Comparer { get; } = comparer;
            public DictionaryView? Keys;
            public DictionaryView? Values;
            public int Version;
        }

        private const string PairName = "System.Collections.Generic.KeyValuePair`2";
        private sealed record BclPair(TypeReference Type, object? Key, object? Value) : IFrameworkValue;

        internal static object? DefaultPair(ManagedVm vm, TypeReference type) =>
            type is GenericInstanceType { GenericArguments.Count: 2 } pair && OpenName(pair) == PairName &&
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(type))
                ? new BclPair(type, vm.Default(pair.GenericArguments[0], GenericContext.Empty),
                    vm.Default(pair.GenericArguments[1], GenericContext.Empty)) : null;

        private static bool TryPair(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (method.Name != ".ctor" || !method.HasThis || method.ReturnType.MetadataType != MetadataType.Void ||
                method.DeclaringType is not GenericInstanceType { GenericArguments.Count: 2 } type ||
                OpenName(type) != PairName || args.Length != 2)
            {
                return false;
            }

            var key = type.GenericArguments[0];
            var value = type.GenericArguments[1];
            if (!Matches(method.Parameters[0].ParameterType, key) || !Matches(method.Parameters[1].ParameterType, value))
            {
                return false;
            }

            var pair = new BclPair(type, CopyElement(vm, key, args[0]), CopyElement(vm, value, args[1]));
            if (construct)
            {
                result = pair;
            }
            else if (target is VmReference slot)
            {
                slot.Value = pair;
            }
            else
            {
                return false;
            }

            return true;
        }

        private sealed class BclIterator(TypeReference type, int length, Func<int, object?> read, Action validate,
            bool arrayEnumerator = false) : IFrameworkValue
        {
            private int index = -1;
            public TypeReference Type => type;
            public bool IsArrayEnumerator => arrayEnumerator;
            public void Reset() => index = -1;
            public object? Current => index >= 0 && index < length ? read(index) : throw new InvalidOperationException();
            public bool MoveNext()
            {
                validate();
                if (index < length)
                {
                    index++;
                }

                return index < length;
            }
            public void Dispose() { }
            public BclIterator Copy() => (BclIterator)MemberwiseClone();
        }

        public static object? CopyValue(object? value) => value switch
        {
            Guid id => (object)id,
            GuestLockScope scope => new GuestLockScope(scope.Type, scope.Gate),
            decimal number => (object)number,
            Half number => (object)number,
            Int128 number => (object)number,
            UInt128 number => (object)number,
            System.Numerics.BigInteger number => (object)number,
            TimeSpan duration => (object)duration,
            DateTime date => (object)date,
            DateTimeOffset stamp => (object)stamp,
            Rune rune => (object)rune,
            Index index => (object)index,
            Range range => (object)range,
            System.Collections.DictionaryEntry entry => (object)entry,
            MemoryView memory => (object)memory,
            SegmentView segment => (object)segment,
            SegmentCursor cursor => cursor.Copy(),
            System.Reflection.ParameterModifier modifier => (object)modifier,
            DictionaryViewCursor cursor when cursor.Type.IsValueType => cursor.Copy(),
            DictionaryEntryCursor cursor => cursor.Copy(),
            BclPair pair => pair with { },
            GuestBuilder builder => builder.Copy(),
            ValueTaskSourceCore core => core.Copy(),
            GuestTuple tuple => tuple.Copy(),
            BclIterator cursor when cursor.Type.IsValueType => cursor.Copy(),
            SpanCursor cursor => cursor.Copy(),
            BclSetCursor cursor when cursor.Type.IsValueType => cursor.Copy(),
            QueueCursor cursor when cursor.Type.IsValueType => cursor.Copy(),
            LinkedListCursor cursor => cursor.Copy(),
            StackCursor cursor when cursor.Type.IsValueType => cursor.Copy(),
            PriorityCursor cursor when cursor.Type.IsValueType => cursor.Copy(),
            InvocationListCursor cursor => cursor,
            _ => value
        };

        private static object? CopyElement(ManagedVm vm, TypeReference element, object? item) =>
            element.IsValueType ? vm.Copy(item) : item;

        private static bool CollectionInterface(object value, TypeReference expected)
        {
            var name = OpenName(expected);
            if (value is LinqQuery && name == "System.Collections.IEnumerable"
                || value is LinqEnumerator && name is "System.Collections.IEnumerator" or "System.IDisposable")
            {
                return true;
            }
            if (value is BclIterator { IsArrayEnumerator: true })
            {
                return name == "System.Collections.IEnumerator";
            }
            if (value is BclIterator or BclSetCursor && name is "System.Collections.IEnumerator" or "System.IDisposable")
            {
                return true;
            }

            if (value is BclList or BclDictionary or BclSet && name == "System.Collections.IEnumerable")
            {
                return true;
            }

            if (value is BclSetCursor setCursor && name == EnumeratorName && expected is GenericInstanceType enumerator)
            {
                return Matches(enumerator.GenericArguments[0], setCursor.Element);
            }
            if (expected is not GenericInstanceType generic || value is not IFrameworkValue { Type: GenericInstanceType actual })
            {
                return false;
            }

            bool supported = value switch
            {
                BclList => name is "System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.IList`1"
                    or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.ICollection`1" or "System.Collections.Generic.IReadOnlyCollection`1",
                BclDictionary => name is "System.Collections.Generic.IDictionary`2" or "System.Collections.Generic.IReadOnlyDictionary`2",
                BclIterator => name == "System.Collections.Generic.IEnumerator`1",
                BclSet => name is SetInterface or ReadOnlySetInterface or CollectionName or ReadOnlyCollectionName or EnumerableName,
                LinqQuery => name == EnumerableName,
                _ => false
            };
            return supported && generic.GenericArguments.Count == actual.GenericArguments.Count &&
                generic.GenericArguments.Zip(actual.GenericArguments).All(pair => Matches(pair.First, pair.Second));
        }

        private static void CheckLength(int length)
        {
            if (length < 0 || length > MaxCollectionLength)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "Collection exceeds the mod size limit.");
            }
        }

        private static bool IsCollectionCopyTo(MethodReference method, TypeReference element) =>
            method.Name == "CopyTo" && method.HasThis && !method.ExplicitThis && !method.HasGenericParameters &&
            method.CallingConvention == MethodCallingConvention.Default && method.ReturnType.MetadataType == MetadataType.Void &&
            method.Parameters is [{ ParameterType: ArrayType { IsVector: true } vector }, { ParameterType.MetadataType: MetadataType.Int32 }] &&
            Matches(vector.ElementType, element);

        private static Array CollectionCopyDestination(object? value, int destinationIndex, int count)
        {
            var destinationArray = (Array?)value ?? throw new ArgumentNullException("destinationArray");
            PortableHostGuards.ThrowIfNegative(destinationIndex);
            if (count > destinationArray.Length - destinationIndex)
            {
                throw new ArgumentException("The destination array has insufficient space.", nameof(destinationArray));
            }

            return destinationArray;
        }

        private static bool TryCollections(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            if (TryBitArray(vm, method, target, args, construct, out result) ||
                TryConcurrentDictionary(vm, method, target, args, construct, out result) ||
                TryDictionaryView(vm, method, target, args, out result) ||
                TryReadOnlyDictionary(vm, method, target, args, construct, out result) ||
                TryReadOnlyCollection(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (target is GuestObject guest)
            {
                if (method.Name == ".ctor" && owner is ListName or DictionaryName or SetName or QueueName or GenericQueueName or PriorityQueueName or StackName or LinkedListName &&
                    vm.IsGuestAssignable(guest.Type, method.DeclaringType))
                {
                    if (!TryCollections(vm, method, generics, null, args, true, out var storage))
                    {
                        return false;
                    }

                    guest.FrameworkBase = storage;
                    if (storage is BclLinkedList linked)
                    {
                        linked.Derived = guest;
                    }
                    return true;
                }
                target = guest.FrameworkBase;
            }
            if (TryLinkedListEnumerator(vm, method, target, args, out result) ||
                TryLinkedList(vm, method, target, args, construct, out result) ||
                TryUntypedDictionary(vm, method, target, out result))
            {
                return true;
            }
            if (TryQueue(vm, method, target, args, construct, out result) || TryGenericQueue(vm, method, target, args, construct, out result) ||
                TryPriorityQueue(vm, method, target, args, construct, out result) || TryGenericStack(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (TryLegacyArrayInterface(vm, method, target, args, out result) ||
                target is Array vector && TryVectorInterface(vm, vector, method, args, out result))
            {
                return true;
            }

            if (TrySet(vm, method, target, args, construct, out result))
            {
                return true;
            }
            if (construct && owner is ListName or DictionaryName)
            {
                return CreateCollection(vm, method, args, out result);
            }
            if (target is BclList legacyList && method.HasThis && args.Length == 0 &&
                method.FullName == "System.Int32 System.Collections.ICollection::get_Count()" && ValidScalarSignature(method))
            {
                result = legacyList.Items.Count;
                return true;
            }
            if (target is BclList sequence && owner is ListName or "System.Collections.Generic.IList`1"
                or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.ICollection`1"
                or "System.Collections.Generic.IReadOnlyCollection`1" or "System.Collections.Generic.IEnumerable`1" or "System.Collections.IEnumerable")
            {
                var list = sequence.Items;
                var itemType = ((GenericInstanceType)sequence.Type).GenericArguments[0];
                switch (method.Name, args.Length)
                {
                    case ("get_Count", 0): result = list.Count; return true;
                    case ("FindIndex", 1) when owner == ListName && method.HasThis && !method.HasGenericParameters &&
                        CapabilityType(method.ReturnType, "System.Int32") && method.Parameters is [var match] &&
                        IsFrameworkGeneric(match.ParameterType, "System.Predicate`1", itemType):
                        var predicate = (BclDelegate?)args[0] ?? throw new ArgumentNullException("match");
                        result = list.FindIndex(item =>
                        {
                            vm.Tick();
                            return (bool)InvokeDelegate(vm, predicate, [CopyElement(vm, itemType, item)])!;
                        });
                        return true;
                    case ("GetRange", 2) when owner == ListName && method.HasThis && !method.HasGenericParameters &&
                        Matches(method.ReturnType, sequence.Type) && method.Parameters is [var indexParam, var countParam] &&
                        CapabilityType(indexParam.ParameterType, "System.Int32") && CapabilityType(countParam.ParameterType, "System.Int32"):
                        var slice = list.GetRange((int)args[0]!, (int)args[1]!);
                        for (int i = 0; i < slice.Count; i++)
                        {
                            vm.Tick();
                            slice[i] = CopyElement(vm, itemType, slice[i]);
                        }
                        result = new BclList(sequence.Type, slice);
                        return true;
                    case ("TrimExcess", 0) when owner == ListName && method.HasThis && !method.HasGenericParameters &&
                        method.ReturnType.MetadataType == MetadataType.Void && !method.HasParameters:
                        list.TrimExcess();
                        return true;
                    case ("get_Capacity", 0) when owner == ListName && method.HasThis && !method.HasGenericParameters &&
                        method.ReturnType.MetadataType == MetadataType.Int32 && !method.HasParameters:
                        result = list.Capacity;
                        return true;
                    case ("AddRange", 1) when owner == ListName && method.HasThis && !method.HasGenericParameters &&
                        method.ReturnType.MetadataType == MetadataType.Void && method.Parameters.Count == 1 &&
                        IsFrameworkGeneric(method.Parameters[0].ParameterType, EnumerableName, itemType):
                        AddListRange(vm, sequence, itemType, method.Parameters[0].ParameterType,
                            args[0] ?? throw new ArgumentNullException("collection"));
                        return true;
                    case ("InsertRange", 2) when owner == ListName && method.HasThis && !method.HasGenericParameters &&
                        method.ReturnType.MetadataType == MetadataType.Void && method.Parameters.Count == 2 &&
                        CapabilityType(method.Parameters[0].ParameterType, "System.Int32") &&
                        IsFrameworkGeneric(method.Parameters[1].ParameterType, EnumerableName, itemType):
                        InsertListRange(vm, sequence, itemType, method.Parameters[1].ParameterType, (int)args[0]!,
                            args[1] ?? throw new ArgumentNullException("collection"));
                        return true;
                    case ("CopyTo", 1) when owner == ListName && method.HasThis && !method.ExplicitThis &&
                        !method.HasGenericParameters && method.CallingConvention == MethodCallingConvention.Default &&
                        method.ReturnType.MetadataType == MetadataType.Void && method.Parameters is [var arrayParam] &&
                        ArrayParameter(arrayParam.ParameterType, itemType):
                    case ("CopyTo", 2) when owner is ListName or CollectionName && IsCollectionCopyTo(method, itemType):
                        int destinationIndex = args.Length == 1 ? 0 : (int)args[1]!;
                        var destination = CollectionCopyDestination(args[0], destinationIndex, list.Count);
                        var destinationElement = vm.ArrayElementType(destination) ?? itemType;
                        bool checkElements = !Matches(itemType, destinationElement);
                        for (int i = 0; i < list.Count; i++)
                        {
                            vm.Tick();
                            var value = list[i];
                            if (checkElements && value != null && !vm.IsInstance(value, destinationElement, GenericContext.Empty))
                            {
                                throw new InvalidCastException();
                            }

                            destination.SetValue(CopyElement(vm, itemType, value), destinationIndex + i);
                        }
                        return true;
                    case ("get_Item", 1): result = CopyElement(vm, itemType, list[(int)args[0]!]); return true;
                    case ("set_Item", 2): list[(int)args[0]!] = CopyElement(vm, itemType, args[1]); sequence.Version++; return true;
                    case ("Add", 1):
                        CheckLength(list.Count + 1);
                        list.Add(CopyElement(vm, itemType, args[0])); sequence.Version++; return true;
                    case ("Insert", 2):
                        CheckLength(list.Count + 1);
                        list.Insert((int)args[0]!, CopyElement(vm, itemType, args[1])); sequence.Version++; return true;
                    case ("RemoveAt", 1): list.RemoveAt((int)args[0]!); sequence.Version++; return true;
                    case ("RemoveRange", 2) when owner == ListName && method.HasThis && !method.ExplicitThis &&
                        !method.HasGenericParameters && method.CallingConvention == MethodCallingConvention.Default &&
                        method.ReturnType.MetadataType == MetadataType.Void && method.Parameters is
                            [{ ParameterType.MetadataType: MetadataType.Int32 }, { ParameterType.MetadataType: MetadataType.Int32 }]:
                        int removed = (int)args[1]!;
                        list.RemoveRange((int)args[0]!, removed);
                        if (removed > 0) sequence.Version++;
                        return true;
                    case ("Remove", 1):
                    case ("Contains", 1):
                    case ("IndexOf", 1):
                        var comparer = new GuestKeyComparer(vm, itemType);
                        int index = list.FindIndex(item => comparer.Equals(item, args[0]));
                        if (method.Name == "Remove" && index >= 0) { list.RemoveAt(index); sequence.Version++; }
                        result = method.Name == "IndexOf" ? index : index >= 0;
                        return true;
                    case ("Clear", 0): list.Clear(); sequence.Version++; return true;
                    case ("Reverse", 0 or 2) when owner == ListName && method.HasThis &&
                        method.ReturnType.MetadataType == MetadataType.Void && method.Parameters is [] or
                            [{ ParameterType.MetadataType: MetadataType.Int32 }, { ParameterType.MetadataType: MetadataType.Int32 }]:
                        list.Reverse(args.Length == 0 ? 0 : (int)args[0]!, args.Length == 0 ? list.Count : (int)args[1]!);
                        sequence.Version++;
                        return true;
                    case ("Sort", _) when owner == ListName && method.HasThis && method.ReturnType.MetadataType == MetadataType.Void:
                        var parameters = method.Parameters;
                        if (parameters.Count == 1 && IsFrameworkGeneric(parameters[0].ParameterType, "System.Comparison`1", itemType))
                        {
                            if (args[0] == null)
                            {
                                throw new ArgumentNullException("comparison");
                            }

                            var comparison = args[0] as BclDelegate ?? throw new InvalidCastException();
                            list.Sort((a, b) => (int)InvokeDelegate(vm, comparison,
                                [CopyElement(vm, itemType, a), CopyElement(vm, itemType, b)])!);
                        }
                        else if (parameters.Count == 0 || (parameters.Count == 1 || parameters.Count == 3 &&
                            parameters[0].ParameterType.MetadataType == MetadataType.Int32 && parameters[1].ParameterType.MetadataType == MetadataType.Int32) &&
                            IsFrameworkGeneric(parameters[^1].ParameterType, "System.Collections.Generic.IComparer`1", itemType))
                        {
                            var order = OrderingComparer(vm, itemType, parameters.Count == 0 ? null : parameters[^1].ParameterType,
                                args.Length == 0 ? null : args[^1]);
                            list.Sort(args.Length == 3 ? (int)args[0]! : 0, args.Length == 3 ? (int)args[1]! : list.Count, order);
                        }
                        else
                        {
                            return false;
                        }

                        sequence.Version++; return true;
                    case ("ToArray", 0):
                        var array = vm.NewArray(itemType, GenericContext.Empty, list.Count);
                        for (int i = 0; i < list.Count; i++)
                        {
                            vm.Tick();
                            array.SetValue(CopyElement(vm, itemType, list[i]), i);
                        }
                        result = array; return true;
                    case ("GetEnumerator", 0):
                        int version = sequence.Version;
                        var cursorType = owner == ListName ? vm.ResolveType(method.ReturnType, generics) :
                            MakeContract(itemType, "System.Collections.Generic", "IEnumerator`1");
                        result = new BclIterator(cursorType, list.Count,
                            i => CopyElement(vm, itemType, list[i]), () =>
                            {
                                if (version != sequence.Version)
                                {
                                    throw new InvalidOperationException("Collection changed during enumeration.");
                                }
                            });
                        return true;
                }
            }
            if (target is BclDictionary { Type: GenericInstanceType mapType } collection &&
                method.Name == "get_Count" && method.HasThis && method.Parameters.Count == 0 &&
                method.ReturnType.MetadataType == MetadataType.Int32 && IsFrameworkGeneric(method.DeclaringType, CollectionName, PairType(mapType)))
            {
                result = collection.Items.Count;
                return true;
            }
            if (target is BclDictionary map && owner is DictionaryName or "System.Collections.Generic.IDictionary`2"
                or "System.Collections.Generic.IReadOnlyDictionary`2" or ReadOnlyCollectionName
                or EnumerableName or "System.Collections.IEnumerable")
            {
                var items = map.Items;
                var types = ((GenericInstanceType)map.Type).GenericArguments;
                object? CopyKey(object value) => CopyElement(vm, types[0], value);
                object? CopyValue(object? value) => CopyElement(vm, types[1], value);
                object Key() => args[0] ?? throw new ArgumentNullException("key");
                switch (method.Name, args.Length)
                {
                    case ("get_Comparer", 0) when owner == DictionaryName:
                        result = map.Comparer ?? GetDefaultComparer(vm, types[0], equality: true); return true;
                    case ("get_Count", 0): result = items.Count; return true;
                    case ("get_Keys", 0) when owner == DictionaryName || owner is "System.Collections.Generic.IDictionary`2" or "System.Collections.Generic.IReadOnlyDictionary`2":
                        result = map.Keys ??= new DictionaryView(map, true); return true;
                    case ("get_Values", 0) when owner == DictionaryName || owner is "System.Collections.Generic.IDictionary`2" or "System.Collections.Generic.IReadOnlyDictionary`2":
                        result = map.Values ??= new DictionaryView(map, false); return true;
                    case ("get_Item", 1): result = CopyValue(items[Key()]); return true;
                    case ("set_Item", 2):
                        if (!items.ContainsKey(Key())) { CheckLength(items.Count + 1); map.Version++; }
                        items[CopyKey(Key())!] = CopyValue(args[1]); return true;
                    case ("Add", 2):
                        CheckLength(items.Count + 1);
                        items.Add(CopyKey(Key())!, CopyValue(args[1])); map.Version++; return true;
                    case ("TryAdd", 2) when owner == DictionaryName && method.ReturnType.MetadataType == MetadataType.Boolean:
                        var key = Key();
                        if (items.Count == MaxCollectionLength)
                        {
                            if (!items.ContainsKey(key))
                            {
                                CheckLength(items.Count + 1);
                            }

                            result = false; return true;
                        }
                        bool added = items.TryAdd(CopyKey(key)!, CopyValue(args[1]));
                        if (added)
                        {
                            map.Version++;
                        }

                        result = added; return true;
                    case ("ContainsKey", 1): result = items.ContainsKey(Key()); return true;
                    case ("ContainsValue", 1) when owner == DictionaryName && method.HasThis && !method.ExplicitThis &&
                        !method.HasGenericParameters && method.CallingConvention == MethodCallingConvention.Default &&
                        method.ReturnType.MetadataType == MetadataType.Boolean &&
                        method.Parameters is [{ ParameterType: var valueType }] && Matches(valueType, types[1]):
                        result = ContainsDictionaryValue(vm, map, types[1], args[0]); return true;
                    case ("Remove", 1):
                        bool removed = items.Remove(Key());
                        if (removed)
                        {
                            map.Version++;
                        }

                        result = removed; return true;
                    case ("Clear", 0): items.Clear(); map.Version++; return true;
                    case ("TryGetValue", 2) when args[1] is VmReference output:
                        bool found = items.TryGetValue(Key(), out var item);
                        output.Value = found ? CopyValue(item) : vm.Default(((GenericInstanceType)map.Type).GenericArguments[1], GenericContext.Empty);
                        result = found; return true;
                    case ("GetEnumerator", 0):
                        var pairType = PairType((GenericInstanceType)map.Type);

                        int version = map.Version;
                        var keys = items.Keys.ToArray();
                        result = new BclIterator(vm.ResolveType(method.ReturnType, generics), keys.Length,
                            i => new BclPair(pairType, CopyKey(keys[i])!, CopyValue(items[keys[i]])), () =>
                            {
                                if (version != map.Version)
                                {
                                    throw new InvalidOperationException("Collection changed during enumeration.");
                                }
                            });
                        return true;
                }
            }
            if (target is BclPair entry && owner == "System.Collections.Generic.KeyValuePair`2")
            {
                switch (method.Name)
                {
                    case "get_Key": result = CopyElement(vm, ((GenericInstanceType)entry.Type).GenericArguments[0], entry.Key); return true;
                    case "get_Value": result = CopyElement(vm, ((GenericInstanceType)entry.Type).GenericArguments[1], entry.Value); return true;
                }
            }
            if (target is BclIterator cursor && args.Length == 0)
            {
                switch (method.Name)
                {
                    case "Reset" when cursor.IsArrayEnumerator && owner == "System.Collections.IEnumerator": cursor.Reset(); return true;
                    case "Dispose": cursor.Dispose(); return true;
                    case "MoveNext": result = cursor.MoveNext(); return true;
                    case "get_Current": result = cursor.Current; return true;
                }
            }
            return false;
        }

        private static bool IsPublicCollectionMember(ManagedVm vm, MethodReference site, TypeDefinition? definition = null)
        {
            definition ??= FrameworkTypeDefinition(site.DeclaringType);
            if (definition == null)
            {
                return false;
            }

            var context = GenericContext.For(site.DeclaringType) with
            {
                Methods = site is GenericInstanceMethod generic ? generic.GenericArguments.ToArray() : []
            };
            return definition.Methods.Any(candidate => candidate.IsPublic && candidate.Name == site.Name &&
                vm.MatchesSignature(site, context, candidate, context));
        }

        private static bool TryArray(ManagedVm vm, MethodReference method, GenericContext generics,
            Array? array, object?[] args, out object? result)
        {
            result = null;
            switch (method.Name)
            {
                case "get_Length" when array is not null: result = array.Length; return true;
                case "get_Rank" when array is not null: result = array.Rank; return true;
                case "GetLength" when array is not null && args is [int dimension]: result = array.GetLength(dimension); return true;
                case "Empty" when method is GenericInstanceMethod empty && empty.GenericArguments.Count == 1:
                    result = vm.EmptyArray(empty.GenericArguments[0], generics); return true;
                case "Fill" when method is GenericInstanceMethod { GenericArguments: [var fillType] } &&
                    !method.HasThis && !method.ExplicitThis && CapabilityType(method.ReturnType, "System.Void") &&
                    args.Length is 2 or 4 && method.Parameters.Count == args.Length &&
                    ArrayParameter(method.Parameters[0].ParameterType, fillType) &&
                    Matches(method.Parameters[1].ParameterType, fillType) &&
                    method.Parameters.Skip(2).All(p => CapabilityType(p.ParameterType, "System.Int32")):
                    var filled = (Array?)args[0] ?? throw new ArgumentNullException("array");
                    int first = args.Length == 2 ? 0 : (int)args[2]!;
                    int count = args.Length == 2 ? filled.Length : (int)args[3]!;
                    if ((uint)first > (uint)filled.Length) throw new ArgumentOutOfRangeException("startIndex");
                    if ((uint)count > (uint)(filled.Length - first)) throw new ArgumentOutOfRangeException("count");
                    if (vm.ArrayElementType(filled) is not { } actual || !Matches(actual, fillType))
                        throw new ArrayTypeMismatchException();
                    for (int i = first; i < first + count; i++)
                    {
                        vm.Tick();
                        filled.SetValue(CopyElement(vm, fillType, args[1]), i);
                    }
                    return true;
                case "IndexOf" when method is GenericInstanceMethod { GenericArguments.Count: 1 } search && !method.HasThis &&
                    args.Length is >= 2 and <= 4 && method.ReturnType.MetadataType == MetadataType.Int32 &&
                    method.Parameters[0].ParameterType is ArrayType { IsVector: true } vector && Matches(vector.ElementType, search.GenericArguments[0]) &&
                    Matches(method.Parameters[1].ParameterType, search.GenericArguments[0]) &&
                    method.Parameters.Skip(2).All(p => p.ParameterType.MetadataType == MetadataType.Int32):
                    var vectorData = args[0] as Array ?? throw new ArgumentNullException("array");
                    int from = args.Length >= 3 ? (int)args[2]! : 0;
                    if ((uint)from > (uint)vectorData.Length)
                    {
                        throw new ArgumentOutOfRangeException("startIndex");
                    }

                    int size = args.Length == 4 ? (int)args[3]! : vectorData.Length - from;
                    if ((uint)size > (uint)(vectorData.Length - from))
                    {
                        throw new ArgumentOutOfRangeException("count");
                    }

                    var equality = new GuestKeyComparer(vm, search.GenericArguments[0]);
                    for (int i = from; i < from + size; i++)
                    {
                        vm.Tick();
                        if (equality.Equals(vectorData.GetValue(i), args[1])) { result = i; return true; }
                    }
                    result = -1; return true;
                case "Find" when method is GenericInstanceMethod find && args.Length == 2:
                    var searched = args[0] as Array ?? throw new ArgumentNullException("array");
                    var predicate = args[1] as BclDelegate ?? throw new ArgumentNullException("match");
                    var element = find.GenericArguments[0];
                    foreach (var item in searched)
                    {
                        vm.Tick();
                        if (InvokeDelegate(vm, predicate, [CopyElement(vm, element, item)]) is true)
                        {
                            result = CopyElement(vm, element, item); return true;
                        }
                    }
                    result = vm.Default(element, GenericContext.Empty); return true;
                case "ConvertAll" when method is GenericInstanceMethod { GenericArguments: [var inputType, var outputType] } &&
                    !method.HasThis && !method.ExplicitThis && method.CallingConvention is MethodCallingConvention.Default or MethodCallingConvention.Generic &&
                    method.Parameters is [var input, var mapping] &&
                    ArrayParameter(input.ParameterType, inputType) && ArrayParameter(method.ReturnType, outputType) &&
                    mapping.ParameterType is GenericInstanceType { GenericArguments: [var fromType, var toType] } converter &&
                    CapabilityType(converter.ElementType, "System.Converter`2") && Matches(fromType, inputType) && Matches(toType, outputType):
                    var source = (Array?)args[0] ?? throw new ArgumentNullException("array");
                    var convert = (BclDelegate?)args[1] ?? throw new ArgumentNullException("converter");
                    var converted = vm.NewArray(outputType, GenericContext.Empty, source.Length, initializeValueElements: false);
                    for (int i = 0; i < source.Length; i++)
                    {
                        vm.Tick();
                        var item = InvokeDelegate(vm, convert, [CopyElement(vm, inputType, source.GetValue(i))]);
                        converted.SetValue(CopyElement(vm, outputType, item), i);
                    }
                    result = converted;
                    return true;
                case "Copy" when args is [Array origin, Array dest, int length]:
                    CopyArray(vm, origin, 0, dest, 0, length); return true;
                case "Copy" when args is [Array origin, int start, Array dest, int end, int length]:
                    CopyArray(vm, origin, start, dest, end, length); return true;
                case "Clear" when args is [Array dest]: ClearArray(vm, dest, 0, dest.Length); return true;
                case "Clear" when args is [Array dest, int start, int length]: ClearArray(vm, dest, start, length); return true;
                case "Resize" when method is GenericInstanceMethod resize && args is [VmReference address, int length]:
                    CheckLength(length);
                    var replacement = vm.NewArray(resize.GenericArguments[0], generics, length);
                    if (address.Value is Array old)
                    {
                        CopyArray(vm, old, 0, replacement, 0, Math.Min(old.Length, length));
                    }

                    address.Value = replacement;
                    return true;
                default: return false;
            }
        }

        private static void ClearArray(ManagedVm vm, Array array, int start, int length)
        {
            Array.Clear(array, start, length);
            if (array.GetType() != typeof(object[]) || vm.ArrayElementType(array) is not { IsValueType: true } element)
            {
                return;
            }

            for (int i = start; i < start + length; i++)
            {
                array.SetValue(vm.Default(element, GenericContext.Empty), i);
            }
        }

        private static void CopyArray(ManagedVm vm, Array src, int start, Array dst, int end, int count)
        {
            if (src.GetType() != typeof(object[]) && dst.GetType() != typeof(object[]))
            {
                Array.Copy(src, start, dst, end, count); return;
            }
            if (start < 0 || end < 0 || count < 0 || count > src.Length - start || count > dst.Length - end)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            var srcType = vm.ArrayElementType(src);
            var dstType = vm.ArrayElementType(dst);
            if (vm.CopyEnumArray(src, start, srcType, dst, end, dstType, count))
            {
                return;
            }
            bool checkElements = dstType != null && (srcType == null || !Matches(srcType, dstType));
            for (int i = 0; i < count; i++)
            {
                vm.Tick();
                int offset = ReferenceEquals(src, dst) && start < end ? count - i - 1 : i;
                var value = src.GetValue(start + offset);
                if (value is null && dstType != null && vm.FindGuestType(dstType) is { IsEnum: true })
                {
                    throw new InvalidCastException();
                }
                if (checkElements && dstType is not null && value is not null && !vm.IsInstance(value, dstType, GenericContext.Empty))
                {
                    if (srcType?.IsValueType == false && dstType.IsValueType)
                    {
                        throw new InvalidCastException();
                    }
                    throw new ArrayTypeMismatchException();
                }

                dst.SetValue(srcType?.IsValueType == true || dstType?.IsValueType == true ? vm.Copy(value) : value, end + offset);
            }
        }
    }
}
