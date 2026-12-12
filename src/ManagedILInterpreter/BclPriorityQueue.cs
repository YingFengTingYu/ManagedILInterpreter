using System.Collections;
using Mono.Cecil;
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
using HostPriorityQueue = ManagedILInterpreter.Portable.PriorityQueue<object?, object?>;
#else
using HostPriorityQueue = System.Collections.Generic.PriorityQueue<object?, object?>;
#endif

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string PriorityQueueName = "System.Collections.Generic.PriorityQueue`2";
        private const string PriorityItemsName = PriorityQueueName + "/UnorderedItemsCollection";

        private sealed class GuestPriorityQueue(GenericInstanceType type, GenericInstanceType tuple, HostPriorityQueue heap, object comparer) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal TypeReference Element => type.GenericArguments[0];
            internal TypeReference Priority => type.GenericArguments[1];
            internal HostPriorityQueue Heap => heap;
            internal object Comparer => comparer;
            internal PriorityItems? Items;

            internal GenericInstanceType Tuple => tuple;

            internal GuestTuple Wrap(ManagedVm vm, (object? Element, object? Priority) entry) =>
                new(vm, Tuple, [Element, Priority], [CopyElement(vm, Element, entry.Element), CopyElement(vm, Priority, entry.Priority)]);
        }

        private sealed record PriorityItems(TypeReference Type, GuestPriorityQueue Queue) : IFrameworkValue;

        private sealed class PriorityCursor(TypeReference type, GuestPriorityQueue queue) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal GuestPriorityQueue Queue => queue;
            internal HostPriorityQueue.UnorderedItemsCollection.Enumerator Cursor = queue.Heap.UnorderedItems.GetEnumerator();
            internal PriorityCursor Copy() => (PriorityCursor)MemberwiseClone();
            internal void Reset()
            {
                IEnumerator boxed = Cursor;
                boxed.Reset();
                Cursor = (HostPriorityQueue.UnorderedItemsCollection.Enumerator)boxed;
            }
        }

        private static bool TryPriorityQueue(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site.HasGenericParameters)
            {
                return false;
            }

            var owner = OpenName(site.DeclaringType);
            var p = site.Parameters;
            if (construct && owner == PriorityQueueName && site.DeclaringType is GenericInstanceType { GenericArguments.Count: 2 } type &&
                site.Name == ".ctor" && site.ReturnType.MetadataType == MetadataType.Void)
            {
                var priority = type.GenericArguments[1];
                var contract = MakeContract(priority, "System.Collections.Generic", "IComparer`1");
                bool hasComparer = p.Count != 0 && Matches(p[^1].ParameterType, contract);
                var comparer = hasComparer ? args[^1] : null;
                int inputs = p.Count - (hasComparer ? 1 : 0);
                if (inputs > 1)
                {
                    return false;
                }

                var tuple = new GenericInstanceType(new TypeReference("System", "ValueTuple`2", type.Module, type.Module.TypeSystem.CoreLibrary, true))
                {
                    GenericArguments = { type.GenericArguments[0], priority }
                };
                var order = OrderingComparer(vm, priority, contract, comparer);
                HostPriorityQueue heap;
                if (inputs == 0)
                {
                    heap = new(order);
                }
                else if (p[0].ParameterType.MetadataType == MetadataType.Int32)
                {
                    int capacity = (int)args[0]!;
                    CheckLength(capacity);
                    heap = new(capacity, order);
                }
                else if (IsFrameworkGeneric(p[0].ParameterType, EnumerableName, tuple))
                {
                    heap = new(PriorityEntries(vm, p[0].ParameterType, tuple, args[0], 0), order);
                }
                else
                {
                    return false;
                }

                result = new GuestPriorityQueue(type, tuple, heap, comparer ?? GetDefaultComparer(vm, priority, false));
                return true;
            }
            if (target is PriorityItems view)
            {
                return TryPriorityItems(vm, site, view, args, out result);
            }

            if (target is PriorityCursor cursor && p.Count == 0 &&
                            owner is PriorityItemsName + "/Enumerator" or EnumeratorName or "System.Collections.IEnumerator" or "System.IDisposable")
            {
                switch (site.Name)
                {
                    case "MoveNext": result = cursor.Cursor.MoveNext(); return true;
                    case "get_Current":
                        result = cursor.Queue.Wrap(vm, owner == "System.Collections.IEnumerator" ?
                        ((object?, object?))((IEnumerator)cursor.Cursor).Current : cursor.Cursor.Current); return true;
                    case "Reset": cursor.Reset(); return true;
                    case "Dispose": cursor.Cursor.Dispose(); return true;
                }
                return false;
            }
            if (owner != PriorityQueueName || target is not GuestPriorityQueue q)
            {
                return false;
            }

            var store = q.Heap;
            switch (site.Name, p.Count)
            {
                case ("get_Count", 0): result = store.Count; return true;
                case ("get_Capacity", 0): result = store.Capacity; return true;
                case ("get_Comparer", 0): result = q.Comparer; return true;
                case ("get_UnorderedItems", 0): result = q.Items ??= new(site.ReturnType, q); return true;
                case ("Clear", 0): store.Clear(); return true;
                case ("TrimExcess", 0): store.TrimExcess(); return true;
                case ("EnsureCapacity", 1) when p[0].ParameterType.MetadataType == MetadataType.Int32:
                    int capacity = (int)args[0]!; CheckLength(capacity); result = store.EnsureCapacity(capacity); return true;
                case ("Peek" or "Dequeue", 0) when Matches(site.ReturnType, q.Element):
                    result = CopyElement(vm, q.Element, site.Name == "Peek" ? store.Peek() : store.Dequeue()); return true;
                case ("Enqueue" or "DequeueEnqueue" or "EnqueueDequeue", 2) when Matches(p[0].ParameterType, q.Element) && Matches(p[1].ParameterType, q.Priority):
                    var item = CopyElement(vm, q.Element, args[0]);
                    var priority = CopyElement(vm, q.Priority, args[1]);
                    if (site.Name == "Enqueue") { CheckLength(store.Count + 1); store.Enqueue(item, priority); }
                    else
                    {
                        result = CopyElement(vm, q.Element, site.Name == "DequeueEnqueue" ? store.DequeueEnqueue(item, priority) : store.EnqueueDequeue(item, priority));
                    }

                    return true;
                case ("TryPeek" or "TryDequeue", 2) when OutSlot(0, q.Element) && OutSlot(1, q.Priority):
                    bool found = site.Name == "TryPeek" ? store.TryPeek(out var element, out var key) : store.TryDequeue(out element, out key);
                    SetOutputs(0, found, element, key); result = found; return true;
                case ("Remove", 4) when Matches(p[0].ParameterType, q.Element) && OutSlot(1, q.Element) && OutSlot(2, q.Priority) &&
                    IsFrameworkGeneric(p[3].ParameterType, EqualityInterface, q.Element):
                    var equality = ResolveEqualityComparer(vm, q.Element, p[3].ParameterType, args[3]);
                    bool removed = store.Remove(args[0], out var removedItem, out var removedKey, equality);
                    SetOutputs(1, removed, removedItem, removedKey); result = removed; return true;
                case ("EnqueueRange", 1) when IsFrameworkGeneric(p[0].ParameterType, EnumerableName, q.Tuple):
                    store.EnqueueRange(PriorityEntries(vm, p[0].ParameterType, q.Tuple, args[0], store.Count)); return true;
                case ("EnqueueRange", 2) when IsFrameworkGeneric(p[0].ParameterType, EnumerableName, q.Element) && Matches(p[1].ParameterType, q.Priority):
                    store.EnqueueRange(PriorityElements(vm, p[0].ParameterType, q.Element, args[0], store.Count), CopyElement(vm, q.Priority, args[1])); return true;
                default: return false;
            }

            bool OutSlot(int i, TypeReference expected) => p[i].ParameterType is ByReferenceType address && Matches(address.ElementType, expected);
            void SetOutputs(int i, bool found, object? element, object? priority)
            {
                ((VmReference)args[i]!).Value = found ? CopyElement(vm, q.Element, element) : vm.Default(q.Element, GenericContext.Empty);
                ((VmReference)args[i + 1]!).Value = found ? CopyElement(vm, q.Priority, priority) : vm.Default(q.Priority, GenericContext.Empty);
            }
        }

        private static IEnumerable<object?> PriorityElements(ManagedVm vm, TypeReference sourceType, TypeReference element, object? source, int count)
        {
            var items = LinqSource(vm, sourceType, element, source ?? throw new ArgumentNullException("items"));
            foreach (var value in items)
            {
                vm.Tick();
                CheckLength(++count);
                yield return CopyElement(vm, element, value);
            }
        }

        private static IEnumerable<(object?, object?)> PriorityEntries(ManagedVm vm, TypeReference sourceType, TypeReference tuple, object? source, int count)
        {
            foreach (var value in PriorityElements(vm, sourceType, tuple, source, count).Cast<GuestTuple>())
            {
                yield return (value.GetItem(0), value.GetItem(1));
            }
        }

        private static bool TryPriorityItems(ManagedVm vm, MethodReference site, PriorityItems view, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(site.DeclaringType);
            if (owner is not (PriorityItemsName or EnumerableName or ReadOnlyCollectionName or "System.Collections.IEnumerable" or "System.Collections.ICollection"))
            {
                return false;
            }

            switch (site.Name, args.Length)
            {
                case ("get_Count", 0): result = view.Queue.Heap.Count; return true;
                case ("get_IsSynchronized", 0): result = false; return true;
                case ("get_SyncRoot", 0): result = view; return true;
                case ("GetEnumerator", 0): result = new PriorityCursor(site.ReturnType, view.Queue); return true;
                case ("CopyTo", 2):
                    var array = (Array?)args[0] ?? throw new ArgumentNullException("array");
                    int start = (int)args[1]!;
                    if (array.Rank != 1 || array.GetLowerBound(0) != 0)
                    {
                        throw new ArgumentException("Expected a zero-based vector.");
                    }

                    PortableHostGuards.ThrowIfNegative(start);
                    if (start > array.Length || array.Length - start < view.Queue.Heap.Count)
                    {
                        throw new ArgumentException("The destination array is too small.");
                    }

                    var element = vm.ArrayElementType(array);
                    if (element is null || !vm.IsGuestAssignable(view.Queue.Tuple, element))
                    {
                        throw new ArgumentException("Incompatible destination array type.");
                    }

                    foreach (var pair in view.Queue.Heap.UnorderedItems) { vm.Tick(); array.SetValue(view.Queue.Wrap(vm, pair), start++); }
                    return true;
                default: return false;
            }
        }
    }
}
