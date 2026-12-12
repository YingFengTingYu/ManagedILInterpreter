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
        private const string EnumerableName = "System.Collections.Generic.IEnumerable`1";
        private const string EnumeratorName = "System.Collections.Generic.IEnumerator`1";

        private sealed record LinqQuery(TypeReference Type, IEnumerable<object?> Items, int Depth, TypeReference? IteratorType = null) : IFrameworkValue;
        private sealed record LinqEnumerator(TypeReference Type, IEnumerator<object?> Cursor, TypeReference ElementType) : IFrameworkValue;

        private static bool TryLinq(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            if (target is GuestGrouping group && method.HasThis && args.Length == 0)
            {
                if (owner == GroupingName && method.Name == "get_Key")
                {
                    result = CopyElement(vm, group.GroupType.GenericArguments[0], group.Items.Key);
                    return true;
                }
                if (owner is EnumerableName or "System.Collections.IEnumerable" && method.Name == "GetEnumerator")
                {
                    var groupElement = group.GroupType.GenericArguments[1];
                    result = new LinqEnumerator(MakeContract(groupElement, "System.Collections.Generic", "IEnumerator`1"), group.Items.GetEnumerator(), groupElement);
                    return true;
                }
            }
            if (owner == "System.Environment" && !method.HasThis && method.Name == "get_CurrentManagedThreadId"
                && args.Length == 0 && method.ReturnType.MetadataType == MetadataType.Int32)
            {
                // The C# compiler uses this in yield iterators to decide whether to reuse the first enumerator.
                result = vm.GuestThreadId;
                return true;
            }
            if (target is LinqQuery query && owner is EnumerableName or "System.Collections.IEnumerable"
                && method.Name == "GetEnumerator" && args.Length == 0)
            {
                var item = ((GenericInstanceType)query.Type).GenericArguments[0];
                result = new LinqEnumerator(MakeContract(item, "System.Collections.Generic", "IEnumerator`1"), query.Items.GetEnumerator(), item);
                return true;
            }
            if (target is LinqEnumerator e && args.Length == 0)
            {
                switch (owner, method.Name)
                {
                    case ("System.Collections.IEnumerator", "MoveNext"): result = e.Cursor.MoveNext(); return true;
                    case (EnumeratorName or "System.Collections.IEnumerator", "get_Current"):
                        result = CopyElement(vm, e.ElementType, e.Cursor.Current);
                        return true;
                    case ("System.Collections.IEnumerator", "Reset"): e.Cursor.Reset(); return true;
                    case ("System.IDisposable", "Dispose"): e.Cursor.Dispose(); return true;
                }
            }
            if (owner != "System.Linq.Enumerable" || method.HasThis)
            {
                return false;
            }

            if (method.Name == "Sum")
            {
                return TryLinqSum(vm, method, args, out result);
            }

            var integer = method.Module.TypeSystem.Int32;
            if (method.Name == "Range" && !method.ExplicitThis && !method.HasGenericParameters &&
                method.CallingConvention == MethodCallingConvention.Default &&
                CapabilityType(method.DeclaringType, "System.Linq.Enumerable", "System.Linq") &&
                IsFrameworkGeneric(method.ReturnType, EnumerableName, integer) &&
                method.Parameters is [{ ParameterType: var first }, { ParameterType: var count }] &&
                CapabilityType(first, "System.Int32") && CapabilityType(count, "System.Int32"))
            {
                int start = (int)args[0]!;
                int length = (int)args[1]!;
                var range = Enumerable.Range(start, length);
                result = length == 0 ? vm.EmptyArray(integer, GenericContext.Empty) :
                    NewQuery(method.ReturnType, range.Select(value => { vm.Tick(); return (object)value; }), null);
                return true;
            }

            if (method is not GenericInstanceMethod generic)
            {
                return false;
            }
            if (method.Name == "GroupBy")
            {
                return TryGroupOrDictionary(vm, generic, args, false, out result);
            }
            if (method.Name == "Concat" && generic.GenericArguments is [var concatItem] &&
                args.Length == 2 && method.Parameters.Count == 2 &&
                IsFrameworkGeneric(method.ReturnType, EnumerableName, concatItem) &&
                Matches(method.Parameters[0].ParameterType, method.ReturnType) &&
                Matches(method.Parameters[1].ParameterType, method.ReturnType))
            {
                var concatFirst = args[0] ?? throw new ArgumentNullException("first");
                var concatSecond = args[1] ?? throw new ArgumentNullException("second");
                if (concatFirst is Array { Length: 0 }) result = concatSecond;
                else if (concatSecond is Array { Length: 0 }) result = concatFirst;
                else
                {
                    var left = LinqSource(vm, method.ReturnType, concatItem, concatFirst);
                    var right = LinqSource(vm, method.ReturnType, concatItem, concatSecond);
                    bool chained = concatFirst is LinqQuery { IteratorType.Name: "Concat2Iterator`1" or "ConcatNIterator`1" } previous &&
                        Matches(previous.Type, method.ReturnType);
                    var iterator = new TypeReference("", chained ? "ConcatNIterator`1" : "Concat2Iterator`1",
                        method.Module, method.DeclaringType.Scope) { DeclaringType = method.DeclaringType };
                    var closed = new GenericInstanceType(iterator) { GenericArguments = { concatItem } };
                    result = NewQuery(method.ReturnType, left.Concat(right), concatFirst, concatSecond, closed);
                }
                return true;
            }

            if (method.Name == "OfType" && generic.GenericArguments.Count == 1 && args.Length == 1 &&
                            method.Parameters is [{ ParameterType.FullName: "System.Collections.IEnumerable" }] &&
                            method.ReturnType is GenericInstanceType filtered && OpenName(filtered) == EnumerableName &&
                            Matches(filtered.GenericArguments[0], generic.GenericArguments[0]))
            {
                var input = args[0] ?? throw new ArgumentNullException("source");
                var itemType = generic.GenericArguments[0];
                var boxedItems = input switch
                {
                    string text => text.Cast<object?>(),
                    LegacyList list => list.Items.Cast<object?>(),
                    Array array => array.Cast<object?>(),
                    _ => LinqSource(vm, method.Parameters[0].ParameterType, method.Module.TypeSystem.Object, input)
                };
                result = NewQuery(filtered, boxedItems.Where(value => { vm.Tick(); return vm.IsInstance(value, itemType, GenericContext.Empty); }), input);
                return true;
            }
            if (method.Name == "ToDictionary")
            {
                return TryGroupOrDictionary(vm, generic, args, true, out result);
            }
            if (method.Name == "SequenceEqual")
            {
                return TrySequenceEqual(vm, generic, args, out result);
            }
            if (method.Name is "Union" or "UnionBy" or "Intersect" or "IntersectBy" or "Except" or "ExceptBy")
            {
                return TryLinqSetOperation(vm, generic, args, out result);
            }

            if (TryLinqOrdering(vm, generic, args, out result))
            {
                return true;
            }
            if (generic.GenericArguments.Count != (method.Name == "Select" ? 2 : 1)
                || args.Length == 0 || method.Name is not ("Where" or "Select" or "Skip" or "Take" or "Any"
                    or "Count" or "Contains" or "Append" or "Prepend" or "First" or "FirstOrDefault" or "Last" or "Reverse" or "Single" or "SingleOrDefault"
                    or "ToArray" or "ToList" or "ToHashSet"))
            {
                return false;
            }
            var element = generic.GenericArguments[0];
            if (method.Parameters[0].ParameterType is not GenericInstanceType sourceType || OpenName(sourceType) != EnumerableName
                || !Matches(sourceType.GenericArguments[0], element))
            {
                return false;
            }
            PortableHostGuards.ThrowIfNull(args[0], "source");
            var source = LinqSource(vm, sourceType, element, args[0]!);
            var output = method.ReturnType;
            var parameters = method.Parameters;
            bool sequenceResult = output is GenericInstanceType sequence && OpenName(sequence) == EnumerableName
                && Matches(sequence.GenericArguments[0], generic.GenericArguments[^1]);
            bool unaryDelegate = parameters.Count >= 2 && parameters[1].ParameterType is GenericInstanceType callbackType
                && OpenName(callbackType) == "System.Func`2" && Matches(callbackType.GenericArguments[0], element)
                && (method.Name == "Select" ? Matches(callbackType.GenericArguments[1], generic.GenericArguments[1])
                    : callbackType.GenericArguments[1].MetadataType == MetadataType.Boolean);
            bool indexedDelegate = parameters.Count == 2 && method.Name is "Select" or "Where" &&
                parameters[1].ParameterType is GenericInstanceType indexed && OpenName(indexed) == "System.Func`3" &&
                PackageAssemblies.IsFramework(PackageAssemblies.Scope(indexed)) && indexed.GenericArguments.Count == 3 &&
                Matches(indexed.GenericArguments[0], element) && Matches(indexed.GenericArguments[1], method.Module.TypeSystem.Int32) &&
                Matches(indexed.GenericArguments[2], method.Name == "Select" ? generic.GenericArguments[1] : method.Module.TypeSystem.Boolean);
            switch (method.Name, args.Length)
            {
                case ("Where", 2) when sequenceResult && unaryDelegate:
                    result = Query(source.Where(Predicate())); return true;
                case ("Select", 2) when sequenceResult && unaryDelegate:
                    var selector = Delegate();
                    result = Query(source.Select(value => InvokeDelegate(vm, selector, [CopyElement(vm, element, value)])));
                    return true;
                case ("Where" or "Select", 2) when sequenceResult && indexedDelegate:
                    var callback = Delegate();
                    object? Indexed(object? value, int index) => InvokeDelegate(vm, callback, [CopyElement(vm, element, value), index]);
                    result = Query(method.Name == "Where" ? source.Where((value, index) => (bool)Indexed(value, index)!) : source.Select(Indexed));
                    return true;
                case ("Skip", 2) when sequenceResult && parameters[1].ParameterType.MetadataType == MetadataType.Int32:
                    result = Query(source.Skip((int)args[1]!)); return true;
                case ("Take", 2) when sequenceResult && parameters[1].ParameterType.MetadataType == MetadataType.Int32:
                    result = Query(source.Take((int)args[1]!)); return true;
                case ("Append" or "Prepend", 2) when sequenceResult && Matches(parameters[1].ParameterType, element):
                    var item = CopyElement(vm, element, args[1]);
                    result = Query(method.Name == "Append" ? source.Append(item) : source.Prepend(item)); return true;
                case ("Any", 1) when output.MetadataType == MetadataType.Boolean: result = source.Any(); return true;
                case ("Any", 2) when output.MetadataType == MetadataType.Boolean && unaryDelegate: result = source.Any(Predicate()); return true;
                case ("Count", 1) when output.MetadataType == MetadataType.Int32: result = source.Count(); return true;
                case ("Count", 2) when output.MetadataType == MetadataType.Int32 && unaryDelegate: result = source.Count(Predicate()); return true;
                case ("Contains", 2 or 3) when output.MetadataType == MetadataType.Boolean && Matches(parameters[1].ParameterType, element) &&
                    (args.Length == 2 || IsFrameworkGeneric(parameters[2].ParameterType, EqualityInterface, element)):
                    var collection = MakeContract(element, "System.Collections.Generic", "ICollection`1");
                    if (args.Length == 2 && vm.IsInstance(args[0], collection, GenericContext.Empty))
                    {
                        result = vm.Call(KeyMethod(collection, "Contains", method.Module.TypeSystem.Boolean, element),
                            GenericContext.Empty, args[0], [args[1]], true);
                        return true;
                    }
                    var equality = args.Length == 2 ? new GuestKeyComparer(vm, element) :
                        ResolveEqualityComparer(vm, element, parameters[2].ParameterType, args[2]);
                    foreach (var value in source)
                    {
                        vm.Tick();
                        if (equality.Equals(value, args[1])) { result = true; return true; }
                    }
                    result = false; return true;
                case ("First", 1) when Matches(output, element): result = CopyElement(vm, element, source.First()); return true;
                case ("First", 2) when Matches(output, element) && unaryDelegate:
                    result = CopyElement(vm, element, source.First(Predicate())); return true;
                case ("FirstOrDefault", 1) when Matches(output, element):
                    result = CopyElement(vm, element, source.FirstOrDefault(vm.Default(element, GenericContext.Empty))); return true;
                case ("FirstOrDefault", 2) when Matches(output, element) && unaryDelegate:
                    result = CopyElement(vm, element, source.FirstOrDefault(Predicate(), vm.Default(element, GenericContext.Empty))); return true;
                case ("FirstOrDefault", 2) when Matches(output, element) && Matches(parameters[1].ParameterType, element):
                    result = CopyElement(vm, element, source.FirstOrDefault(args[1])); return true;
                case ("FirstOrDefault", 3) when Matches(output, element) && unaryDelegate && Matches(parameters[2].ParameterType, element):
                    result = CopyElement(vm, element, source.FirstOrDefault(Predicate(), args[2])); return true;
                case ("Last", 1) when !method.ExplicitThis && IsFrameworkGeneric(sourceType, EnumerableName, element) && Matches(output, element):
                    result = LinqLast(vm, element, args[0]!, source); return true;
                case ("Reverse", 1) when !method.ExplicitThis && IsFrameworkGeneric(sourceType, EnumerableName, element) &&
                    IsFrameworkGeneric(output, EnumerableName, element):
                    result = args[0] is Array { Length: 0 } empty && vm.IsInstance(empty, new ArrayType(element), GenericContext.Empty)
                        ? vm.EmptyArray(element, GenericContext.Empty) : Query(OrderingSource(vm, source, element).Reverse());
                    return true;
                case ("Single", 1) when Matches(output, element):
                    result = CopyElement(vm, element, source.Single()); return true;
                case ("Single", 2) when Matches(output, element) && unaryDelegate:
                    result = CopyElement(vm, element, source.Single(Predicate())); return true;
                case ("SingleOrDefault", 1) when Matches(output, element):
                    result = CopyElement(vm, element, source.SingleOrDefault(vm.Default(element, GenericContext.Empty))); return true;
                case ("SingleOrDefault", 2) when Matches(output, element) && unaryDelegate:
                    result = CopyElement(vm, element, source.SingleOrDefault(Predicate(), vm.Default(element, GenericContext.Empty))); return true;
                case ("ToHashSet", 1 or 2) when output is GenericInstanceType hashSet && IsFrameworkGeneric(hashSet, SetName, element) &&
                    (args.Length == 1 || IsFrameworkGeneric(parameters[1].ParameterType, EqualityInterface, element)):
                    var comparer = args.Length == 2 ? args[1] : null;
                    var comparerType = MakeContract(element, "System.Collections.Generic", "IEqualityComparer`1");
                    var unique = new BclSet(hashSet, new GuestSetStorage(ResolveEqualityComparer(vm, element, comparerType, comparer)), comparer);
                    foreach (var value in source)
                    {
                        vm.Tick();
                        AddSetItem(vm, unique, value);
                    }
                    result = unique; return true;
                case ("ToArray", 1) when output is ArrayType { IsVector: true } array && Matches(array.ElementType, element):
                case ("ToList", 1) when output is GenericInstanceType listType && OpenName(listType) == ListName && Matches(listType.GenericArguments[0], element):
                    var list = method.Name == "ToList" ? new BclList(output) : null;
                    var items = list?.Items ?? [];
                    foreach (var value in source)
                    {
                        vm.Tick();
                        CheckLength(items.Count + 1);
                        items.Add(CopyElement(vm, element, value));
                    }
                    if (list is not null)
                    {
                        result = list;
                    }
                    else
                    {
                        var materialized = vm.NewArray(element, GenericContext.Empty, items.Count);
                        for (int i = 0; i < items.Count; i++)
                        {
                            materialized.SetValue(items[i], i);
                        }

                        result = materialized;
                    }
                    return true;
            }
            return false;

            BclDelegate Delegate()
            {
                PortableHostGuards.ThrowIfNull(args[1], method.Name == "Select" ? "selector" : "predicate");
                return args[1] as BclDelegate ?? throw new InvalidCastException("Expected a managed delegate.");
            }

            Func<object?, bool> Predicate()
            {
                var callback = Delegate();
                return value => (bool)InvokeDelegate(vm, callback, [CopyElement(vm, element, value)])!;
            }

            LinqQuery Query(IEnumerable<object?> items) => NewQuery(output, items, args[0]);
        }

        private static object? LinqLast(ManagedVm vm, TypeReference element, object source, IEnumerable<object?> items)
        {
            var list = MakeContract(element, "System.Collections.Generic", "IList`1");
            if (vm.IsInstance(source, list, GenericContext.Empty))
            {
                var collection = MakeContract(element, "System.Collections.Generic", "ICollection`1");
                var integer = element.Module.TypeSystem.Int32;
                int count = (int)vm.Call(KeyMethod(collection, "get_Count", integer), GenericContext.Empty, source, [], true)!;
                if (count > 0)
                    return CopyElement(vm, element, vm.Call(KeyMethod(list, "get_Item", element, integer),
                        GenericContext.Empty, source, [count - 1], true));
            }
            else
            {
                using var cursor = items.GetEnumerator();
                if (cursor.MoveNext())
                {
                    object? last;
                    do
                    {
                        vm.Tick();
                        last = cursor.Current;
                    } while (cursor.MoveNext());
                    return CopyElement(vm, element, last);
                }
            }
            throw new InvalidOperationException("Sequence contains no elements");
        }

        private static bool TrySequenceEqual(ManagedVm vm, GenericInstanceMethod method, object?[] args, out object? result)
        {
            result = null;
            if (method.ExplicitThis || method.GenericArguments.Count != 1 || args.Length is not (2 or 3) ||
                !CapabilityType(method.DeclaringType, "System.Linq.Enumerable", "System.Linq") ||
                !CapabilityType(method.ReturnType, "System.Boolean"))
            {
                return false;
            }

            var element = method.GenericArguments[0];
            var parameters = method.Parameters;
            if (!IsFrameworkGeneric(parameters[0].ParameterType, EnumerableName, element) ||
                !IsFrameworkGeneric(parameters[1].ParameterType, EnumerableName, element) ||
                args.Length == 3 && !IsFrameworkGeneric(parameters[2].ParameterType, EqualityInterface, element))
            {
                return false;
            }

            var first = args[0] ?? throw new ArgumentNullException("first");
            var second = args[1] ?? throw new ArgumentNullException("second");
            var equality = args.Length == 2 ? new GuestKeyComparer(vm, element) :
                ResolveEqualityComparer(vm, element, parameters[2].ParameterType, args[2]);

            var collection = MakeContract(element, "System.Collections.Generic", "ICollection`1");
            if (vm.IsInstance(first, collection, GenericContext.Empty) && vm.IsInstance(second, collection, GenericContext.Empty))
            {
                var integer = method.Module.TypeSystem.Int32;
                var count = KeyMethod(collection, "get_Count", integer);
                int Count(object source) => (int)vm.Call(count, GenericContext.Empty, source, [], true)!;
                if (Count(first) != Count(second))
                {
                    result = false;
                    return true;
                }

                var list = MakeContract(element, "System.Collections.Generic", "IList`1");
                if (vm.IsInstance(first, list, GenericContext.Empty) && vm.IsInstance(second, list, GenericContext.Empty))
                {
                    int length = Count(first);
                    var indexer = KeyMethod(list, "get_Item", element, integer);
                    for (int i = 0; i < length; i++)
                    {
                        vm.Tick();
                        object?[] index = [i];
                        var leftItem = vm.Call(indexer, GenericContext.Empty, first, index, true);
                        var rightItem = vm.Call(indexer, GenericContext.Empty, second, index, true);
                        if (!ElementsEqual(leftItem, rightItem))
                        {
                            result = false;
                            return true;
                        }
                    }
                    result = true;
                    return true;
                }
            }

            using var left = LinqSource(vm, parameters[0].ParameterType, element, first).GetEnumerator();
            using var right = LinqSource(vm, parameters[1].ParameterType, element, second).GetEnumerator();
            while (left.MoveNext())
            {
                vm.Tick();
                if (!right.MoveNext() || !ElementsEqual(left.Current, right.Current))
                {
                    result = false;
                    return true;
                }
            }
            result = !right.MoveNext();
            return true;

            bool ElementsEqual(object? x, object? y) =>
                equality.Equals(CopyElement(vm, element, x), CopyElement(vm, element, y));
        }

        private static LinqQuery NewQuery(TypeReference output, IEnumerable<object?> items, object? input,
            object? second = null, TypeReference? iteratorType = null)
        {
            int depth = 1 + Math.Max((input as LinqQuery)?.Depth ?? 0, (second as LinqQuery)?.Depth ?? 0);
            if (depth > 96)
            {
                throw new VmLimitException("Managed mod LINQ query depth exceeded.");
            }
            return new LinqQuery(output, items, depth, iteratorType);
        }

        private static IEnumerable<object?> LinqSource(ManagedVm vm, TypeReference sourceType, TypeReference element, object source)
        {
            return source switch
            {
                string text when element.MetadataType == MetadataType.Char => text.Cast<object?>(),
                LinqQuery query => query.Items,
                BclList list => list.Items,
                ReadOnlyView or ReadOnlyDictionaryValue or BclLinkedList or ConcurrentMap => new GuestEnumerable(vm, sourceType, element, source),
                DictionaryView view => view.Items.Select(value => CopyElement(vm, view.Element, value)),
                MetadataList metadata => metadata.Items,
                BclSet set => set.Items,
                BclQueue queue => queue.Items,
                GenericQueue queue => queue.Items,
                GenericStack stack => stack.Items,
                PriorityItems view => view.Queue.Heap.UnorderedItems.Select(pair => (object?)view.Queue.Wrap(vm, pair)),
                GuestGrouping group => group.Items,
                Array { Rank: 1 } array => array.Cast<object?>(),
                BclDictionary { Type: GenericInstanceType type } map => map.Items.Select(p => (object?)new BclPair(PairType(type),
                    CopyElement(vm, type.GenericArguments[0], p.Key)!, CopyElement(vm, type.GenericArguments[1], p.Value))),
                FSharpList list => EnumerateFSharp(vm, list),
                GuestObject guest when vm.IsInstance(guest, sourceType, GenericContext.Empty) =>
                    new GuestEnumerable(vm, sourceType, element, guest),
                _ => throw new VmFaultException($"Unsupported LINQ source for '{sourceType.FullName}'.")
            };
        }

        private static IEnumerable<object?> EnumerateFSharp(ManagedVm vm, FSharpList list)
        {
            for (var node = list; !node.Empty; node = node.Tail!)
            {
                vm.Tick();
                yield return node.Head;
            }
        }

        // Forward interface calls into interpreted code, including explicit implementations.
        // GetEnumerator runs afresh on each enumeration; disposing the adapter executes guest finally blocks.
        private sealed class GuestEnumerable(ManagedVm vm, TypeReference type, TypeReference element, object source) : IEnumerable<object?>
        {
            public IEnumerator<object?> GetEnumerator()
            {
                var module = element.Module;
                var scope = module.TypeSystem.CoreLibrary;
                var generic = new GenericInstanceType(new TypeReference("System.Collections.Generic", "IEnumerator`1", module, scope));
                generic.GenericArguments.Add(element);
                var enumerator = new TypeReference("System.Collections", "IEnumerator", module, scope);
                bool untyped = type.FullName == "System.Collections.IEnumerable";
                var contract = untyped ? (TypeReference)enumerator : generic;
                var get = new MethodReference("GetEnumerator", contract, type) { HasThis = true };
                var cursor = vm.Call(get, GenericContext.Empty, source, [], true)
                    ?? throw new NullReferenceException("Guest GetEnumerator returned null.");
                var disposable = new TypeReference("System", "IDisposable", module, scope);
                return new GuestCursor(vm, cursor, new("MoveNext", module.TypeSystem.Boolean, enumerator) { HasThis = true },
                    new("get_Current", untyped ? module.TypeSystem.Object : element, contract) { HasThis = true },
                    !untyped || vm.IsInstance(cursor, disposable, GenericContext.Empty) ?
                        new("Dispose", module.TypeSystem.Void, disposable) { HasThis = true } : null);
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class GuestCursor(ManagedVm vm, object cursor, MethodReference move, MethodReference current,
            MethodReference? dispose) : IEnumerator<object?>
        {
            public bool MoveNext() => (bool)vm.Call(move, GenericContext.Empty, cursor, [], true)!;
            public object? Current => vm.Call(current, GenericContext.Empty, cursor, [], true);
            object? IEnumerator.Current => Current;
            public void Dispose()
            {
                if (dispose != null)
                {
                    vm.Call(dispose, GenericContext.Empty, cursor, [], true);
                }
            }
            public void Reset() => throw new NotSupportedException();
        }
    }
}
