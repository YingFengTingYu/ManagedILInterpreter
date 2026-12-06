using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string OrderedEnumerableName = "System.Linq.IOrderedEnumerable`1";

        private static bool TryLinqOrdering(ManagedVm vm, GenericInstanceMethod method, object?[] args, out object? result)
        {
            result = null;
            string name = method.Name;
            if (name is not ("OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or "Distinct" or "DistinctBy"))
            {
                return false;
            }
            bool distinct = name is "Distinct" or "DistinctBy";
            bool secondary = name is "ThenBy" or "ThenByDescending";
            bool keyed = name != "Distinct";
            int required = keyed ? 2 : 1;
            if (method.GenericArguments.Count != required || args.Length < required || args.Length > required + 1)
            {
                return false;
            }
            var element = method.GenericArguments[0];
            var key = method.GenericArguments[^1];
            var sourceType = method.Parameters[0].ParameterType;
            if (!IsFrameworkGeneric(sourceType, secondary ? OrderedEnumerableName : EnumerableName, element) ||
                !IsFrameworkGeneric(method.ReturnType, distinct ? EnumerableName : OrderedEnumerableName, element))
            {
                return false;
            }
            if (keyed && (method.Parameters[1].ParameterType is not GenericInstanceType selectorType
                || OpenName(selectorType) != "System.Func`2" || !PackageAssemblies.IsFramework(PackageAssemblies.Scope(selectorType))
                || selectorType.GenericArguments.Count != 2
                || !Matches(selectorType.GenericArguments[0], element) || !Matches(selectorType.GenericArguments[1], key)))
            {
                return false;
            }
            TypeReference? comparerType = args.Length > required ? method.Parameters[required].ParameterType : null;
            if (comparerType is not null && !IsFrameworkGeneric(comparerType,
                distinct ? "System.Collections.Generic.IEqualityComparer`1" : "System.Collections.Generic.IComparer`1", key))
            {
                return false;
            }

            var input = args[0] ?? throw new ArgumentNullException("source");
            var source = LinqSource(vm, sourceType, element, input);
            BclDelegate? selector = null;
            if (keyed)
            {
                ArgumentNullException.ThrowIfNull(args[1], "keySelector");
                selector = args[1] as BclDelegate ?? throw new InvalidCastException("Expected a key selector.");
            }
            object? SelectKey(object? item) => selector is null ? item :
                InvokeDelegate(vm, selector, [CopyElement(vm, element, item)]);

            if (distinct)
            {
                var equality = comparerType is null ? new GuestKeyComparer(vm, key) :
                    ResolveEqualityComparer(vm, key, comparerType, args[required]);
                result = NewQuery(method.ReturnType, DistinctItems(vm, source, key, SelectKey, equality), input);
                return true;
            }

            var comparer = OrderingComparer(vm, key, comparerType, comparerType is null ? null : args[required]);
            IOrderedEnumerable<object?> ordered;
            if (secondary)
            {
                if (source is not IOrderedEnumerable<object?> preceding)
                {
                    throw new VmFaultException("ThenBy requires an ordered mod LINQ query.");
                }
                ordered = name == "ThenBy" ? preceding.ThenBy(SelectKey, comparer) : preceding.ThenByDescending(SelectKey, comparer);
            }
            else
            {
                var bounded = OrderingSource(vm, source, element);
                ordered = name == "OrderBy" ? bounded.OrderBy(SelectKey, comparer) : bounded.OrderByDescending(SelectKey, comparer);
            }
            result = NewQuery(method.ReturnType, ordered, input);
            return true;
        }

        private static IEnumerable<object?> OrderingSource(ManagedVm vm, IEnumerable<object?> source, TypeReference element)
        {
            int count = 0;
            foreach (var item in source)
            {
                vm.Tick();
                CheckLength(++count);
                yield return CopyElement(vm, element, item);
            }
        }

        private static IComparer<object?> OrderingComparer(ManagedVm vm, TypeReference key, TypeReference? type, object? comparer)
        {
            if (comparer is null)
            {
                return Comparer<object?>.Create((x, y) => { vm.Tick(); return CompareKeys(vm, key, x, y); });
            }
            if (!vm.IsInstance(comparer, type!, GenericContext.Empty))
            {
                throw new InvalidCastException("Expected a key comparer.");
            }
            var compare = new MethodReference("Compare", key.Module.TypeSystem.Int32, type) { HasThis = true };
            compare.Parameters.Add(new ParameterDefinition(key));
            compare.Parameters.Add(new ParameterDefinition(key));
            return Comparer<object?>.Create((x, y) =>
            {
                vm.Tick();
                return (int)vm.Call(compare, GenericContext.Empty, comparer,
                    [CopyElement(vm, key, x), CopyElement(vm, key, y)], true)!;
            });
        }

        private static IEnumerable<object?> DistinctItems(ManagedVm vm, IEnumerable<object?> source, TypeReference key,
            Func<object?, object?> selector, IEqualityComparer<object?> equality)
        {
            var seen = new HashSet<object?>(equality);
            foreach (var item in source)
            {
                vm.Tick();
                if (seen.Add(CopyElement(vm, key, selector(item))))
                {
                    CheckLength(seen.Count);
                    yield return item;
                }
            }
        }
    }
}
