using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryLinqSetOperation(ManagedVm vm, GenericInstanceMethod method, object?[] args, out object? result)
        {
            result = null;
            bool byKey = method.Name is "UnionBy" or "ExceptBy" or "IntersectBy";
            bool union = method.Name is "Union" or "UnionBy";
            int required = byKey ? 3 : 2;
            if (method.GenericArguments.Count != (byKey ? 2 : 1) || args.Length < required || args.Length > required + 1)
            {
                return false;
            }
            var element = method.GenericArguments[0];
            var key = method.GenericArguments[^1];
            var rightElement = union ? element : key;
            var parameters = method.Parameters;
            if (!IsFrameworkGeneric(parameters[0].ParameterType, EnumerableName, element) ||
                !IsFrameworkGeneric(parameters[1].ParameterType, EnumerableName, rightElement) ||
                !IsFrameworkGeneric(method.ReturnType, EnumerableName, element) ||
                byKey && !GenericSignature(parameters[2].ParameterType, "System.Func`2", element, key) ||
                args.Length > required && !IsFrameworkGeneric(parameters[required].ParameterType, EqualityInterface, key))
            {
                return false;
            }

            var first = args[0] ?? throw new ArgumentNullException("first");
            var second = args[1] ?? throw new ArgumentNullException("second");
            var selector = byKey ? Selector(args[2], "keySelector") : null;
            object? KeyOf(object? item) => selector is null ? item :
                InvokeDelegate(vm, selector, [CopyElement(vm, element, item)]);
            var equality = args.Length == required ? new GuestKeyComparer(vm, key) :
                ResolveEqualityComparer(vm, key, parameters[required].ParameterType, args[required]);
            var left = LinqSource(vm, parameters[0].ParameterType, element, first);
            var right = LinqSource(vm, parameters[1].ParameterType, rightElement, second);
            IEnumerable<object?> items;
            if (method.Name == "Union")
            {
                var supplied = args.Length > required ? args[^1] : null;
                if (left is UnionElements previous && Matches(previous.Element, element) &&
                    Equivalent(supplied, previous.Comparer))
                {
                    items = new UnionElements(vm, element, previous.Sources.Concat(right), previous.Comparer, previous.Equality);
                }
                else
                {
                    items = new UnionElements(vm, element, left.Concat(right), supplied, equality);
                }
            }
            else
            {
                items = union ? DistinctItems(vm, left.Concat(right), key, KeyOf, equality) : Filter();
            }
            result = NewQuery(method.ReturnType, items, first, second);
            return true;

            bool Equivalent(object? current, object? previous)
            {
                if (ReferenceEquals(current, previous)) return true;
                if (current is null) return ObjectKeyEquals(vm, previous, GetDefaultComparer(vm, element, equality: true));
                return ObjectKeyEquals(vm, current, previous ?? GetDefaultComparer(vm, element, equality: true));
            }

            IEnumerable<object?> Filter()
            {
                HashSet<object?> keys;
                if (second is BclSet set && Matches(set.Element, key))
                {
                    keys = new HashSet<object?>(set.Items, equality);
                }
                else
                {
                    keys = new HashSet<object?>(equality);
                    foreach (var item in right)
                    {
                        vm.Tick();
                        if (keys.Add(CopyElement(vm, key, item))) CheckLength(keys.Count);
                    }
                }
                bool intersect = method.Name is "Intersect" or "IntersectBy";
                foreach (var item in left)
                {
                    vm.Tick();
                    var itemKey = KeyOf(item);
                    if (intersect)
                    {
                        if (keys.Remove(itemKey)) yield return item;
                    }
                    else if (keys.Add(CopyElement(vm, key, itemKey)))
                    {
                        CheckLength(keys.Count);
                        yield return item;
                    }
                }
            }
        }

        // Keep the sources of a plain Union so that extending it with an equivalent
        // comparer calls the original comparer only once per input element.
        private sealed class UnionElements(ManagedVm vm, TypeReference element, IEnumerable<object?> sources,
            object? comparer, IEqualityComparer<object?> equality) : IEnumerable<object?>
        {
            internal TypeReference Element => element;
            internal IEnumerable<object?> Sources => sources;
            internal object? Comparer => comparer;
            internal IEqualityComparer<object?> Equality => equality;
            public IEnumerator<object?> GetEnumerator() =>
                DistinctItems(vm, sources, element, static item => item, equality).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
