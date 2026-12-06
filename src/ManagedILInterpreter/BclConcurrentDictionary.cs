using System.Collections.Concurrent;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string ConcurrentDictionaryName = "System.Collections.Concurrent.ConcurrentDictionary`2";

        private sealed class ConcurrentMap(GenericInstanceType type, IEqualityComparer<object?> comparer, int capacity = 31) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal TypeReference Key => type.GenericArguments[0];
            internal TypeReference Value => type.GenericArguments[1];
            internal GenericInstanceType Pair { get; } = PairType(type);

            // No background worker is needed. One stripe suffices for the execution thread,
            // and the framework cursor retains the collection's mutation-tolerant semantics.
            internal ConcurrentDictionary<object, object?> Items { get; } = new(1, capacity, comparer);
        }

        private sealed class ConcurrentMapCursor(ManagedVm vm, ConcurrentMap map) : IEnumerator<object?>
        {
            private readonly IEnumerator<KeyValuePair<object, object?>> cursor = map.Items.GetEnumerator();
            public object Current => new BclPair(map.Pair,
                CopyElement(vm, map.Key, cursor.Current.Key) ?? vm.Default(map.Key, GenericContext.Empty),
                CopyElement(vm, map.Value, cursor.Current.Value) ?? vm.Default(map.Value, GenericContext.Empty));
            public bool MoveNext() => cursor.MoveNext();
            public void Reset() => cursor.Reset();
            public void Dispose() => cursor.Dispose();
        }

        private static bool TryConcurrentDictionary(ManagedVm vm, MethodReference site, object? target,
            object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = OpenName(site.DeclaringType);
            var map = target as ConcurrentMap;
            if ((!construct || owner != ConcurrentDictionaryName) && (map == null || owner is not
                (ConcurrentDictionaryName or GenericDictionaryInterface or "System.Collections.Generic.IReadOnlyDictionary`2" or
                 CollectionName or ReadOnlyCollectionName or EnumerableName or "System.Collections.IEnumerable")))
            {
                return false;
            }

            if (!site.HasThis || site.ExplicitThis || site.Parameters.Count != args.Length ||
                FrameworkTypeDefinition(site.DeclaringType) is not { } definition ||
                owner == ConcurrentDictionaryName && definition.Module.Assembly.Name.Name != "System.Collections.Concurrent" ||
                map != null && !vm.IsGuestAssignable(map.Type, site.DeclaringType))
            {
                return false;
            }

            if (!IsPublicCollectionMember(vm, site, definition))
            {
                return false;
            }

            if (construct && site.Name == ".ctor" && site.DeclaringType is GenericInstanceType type)
            {
                var key = type.GenericArguments[0];
                if (site.Parameters is [var comparer] && IsFrameworkGeneric(comparer.ParameterType, EqualityInterface, key))
                {
                    result = new ConcurrentMap(type, ResolveEqualityComparer(vm, key, comparer.ParameterType, args[0]));
                    return true;
                }
                if (args.Length == 0)
                {
                    result = new ConcurrentMap(type, new GuestKeyComparer(vm, key));
                    return true;
                }
                if (site.Parameters.Count is 2 or 3 && CapabilityType(site.Parameters[0].ParameterType, "System.Int32") &&
                    CapabilityType(site.Parameters[1].ParameterType, "System.Int32") &&
                    (args.Length == 2 || IsFrameworkGeneric(site.Parameters[2].ParameterType, EqualityInterface, key)))
                {
                    int concurrencyLevel = (int)args[0]!;
                    if (concurrencyLevel <= 0 && concurrencyLevel != -1) throw new ArgumentOutOfRangeException(nameof(concurrencyLevel));
                    int capacity = (int)args[1]!;
                    ArgumentOutOfRangeException.ThrowIfNegative(capacity);
                    CheckLength(capacity);
                    var equality = args.Length == 3 ? ResolveEqualityComparer(vm, key, site.Parameters[2].ParameterType, args[2]) : new GuestKeyComparer(vm, key);
                    result = new ConcurrentMap(type, equality, capacity);
                    return true;
                }
                return false;
            }

            if (map == null)
            {
                return false;
            }

            var items = map.Items;
            object Key() => args[0] ?? throw new ArgumentNullException("key");
            object StoredKey(object key) => CopyElement(vm, map.Key, key)!;
            object? Value(object? value) => CopyElement(vm, map.Value, value);
            void CheckRoom(object key)
            {
                if (items.Count >= MaxCollectionLength && !items.ContainsKey(key))
                {
                    CheckLength(items.Count + 1);
                }
            }

            switch (site.Name, args.Length)
            {
                case ("get_Count", 0): result = items.Count; return true;
                case ("get_IsEmpty", 0): result = items.IsEmpty; return true;
                case ("get_Item", 1): result = Value(items[Key()]); return true;
                case ("set_Item", 2):
                    var index = Key();
                    CheckRoom(index);
                    items[StoredKey(index)] = Value(args[1]);
                    return true;
                case ("TryAdd" or "Add", 2):
                    var insertion = Key();
                    CheckRoom(insertion);
                    bool added = items.TryAdd(StoredKey(insertion), Value(args[1]));
                    if (site.Name == "Add" && !added)
                    {
                        throw new ArgumentException("An element with the same key already exists.", "key");
                    }
                    result = site.Name == "TryAdd" ? added : null;
                    return true;
                case ("ContainsKey", 1): result = items.ContainsKey(Key()); return true;
                case ("TryGetValue" or "TryRemove", 2) when args[1] is VmReference destination:
                    bool found = site.Name == "TryGetValue"
                        ? items.TryGetValue(Key(), out var value) : items.TryRemove(Key(), out value);
                    destination.Value = found ? Value(value) : vm.Default(map.Value, GenericContext.Empty);
                    result = found;
                    return true;
                case ("Remove", 1) when owner == GenericDictionaryInterface:
                    result = items.TryRemove(Key(), out _);
                    return true;
                case ("Clear", 0): items.Clear(); return true;
                case ("GetOrAdd", 2 or 3):
                    var lookup = Key();
                    bool factory = args.Length == 3 || !Matches(site.Parameters[1].ParameterType, map.Value);
                    var buildValue = factory ? (BclDelegate?)args[1] ?? throw new ArgumentNullException("valueFactory") : null;
                    if (!items.TryGetValue(lookup, out var stored))
                    {
                        var proposed = buildValue == null ? args[1] : InvokeDelegate(vm, buildValue, args.Length == 2
                            ? [StoredKey(lookup)] : [StoredKey(lookup), args[2]]);
                        CheckRoom(lookup);
                        stored = items.GetOrAdd(StoredKey(lookup), Value(proposed));
                    }
                    result = Value(stored);
                    return true;
                case ("AddOrUpdate", 3) when Matches(site.Parameters[1].ParameterType, map.Value):
                    var updateKey = StoredKey(Key());
                    var update = (BclDelegate?)args[2] ?? throw new ArgumentNullException("updateValueFactory");
                    var equality = new GuestKeyComparer(vm, map.Value);
                    while (true)
                    {
                        vm.Tick();
                        if (items.TryGetValue(updateKey, out var previous))
                        {
                            var next = Value(InvokeDelegate(vm, update, [StoredKey(updateKey), Value(previous)]));
                            if (items.TryGetValue(updateKey, out var current) && equality.Equals(previous, current))
                            {
                                items[updateKey] = next;
                                result = Value(next);
                                return true;
                            }
                        }
                        else
                        {
                            CheckRoom(updateKey);
                            var addValue = Value(args[1]);
                            if (items.TryAdd(updateKey, addValue))
                            {
                                result = Value(addValue);
                                return true;
                            }
                        }
                    }
                case ("GetEnumerator", 0):
                    result = new LinqEnumerator(MakeContract(map.Pair, "System.Collections.Generic", "IEnumerator`1"),
                        new ConcurrentMapCursor(vm, map), map.Pair);
                    return true;
                default: return false;
            }
        }
    }
}
