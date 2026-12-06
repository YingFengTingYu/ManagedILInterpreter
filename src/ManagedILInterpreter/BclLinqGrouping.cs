using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string GroupingName = "System.Linq.IGrouping`2";
        private sealed record GuestGrouping(GenericInstanceType GroupType, IGrouping<object?, object?> Items) : IFrameworkValue
        {
            public TypeReference Type => GroupType;
        }

        private static bool GenericSignature(TypeReference type, string name, params TypeReference[] inputs) =>
            type is GenericInstanceType generic && OpenName(type) == name && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) &&
            generic.GenericArguments.Count == inputs.Length && generic.GenericArguments.Zip(inputs).All(pair => Matches(pair.First, pair.Second));

        private static BclDelegate Selector(object? callback, string name)
        {
            ArgumentNullException.ThrowIfNull(callback, name);
            return callback as BclDelegate ?? throw new InvalidCastException("Expected a managed query selector.");
        }

        private static bool TryGroupOrDictionary(ManagedVm vm, GenericInstanceMethod method, object?[] args, bool dictionary, out object? result)
        {
            result = null;
            var g = method.GenericArguments;
            var p = method.Parameters;
            if (g.Count < 2 || p.Count < 2)
            {
                return false;
            }

            var sourceType = g[0];
            var key = g[1];
            if (!IsFrameworkGeneric(p[0].ParameterType, EnumerableName, sourceType) ||
                !GenericSignature(p[1].ParameterType, "System.Func`2", sourceType, key))
            {
                return false;
            }

            bool hasComparer = IsFrameworkGeneric(p[^1].ParameterType, EqualityInterface, key);
            int end = p.Count - (hasComparer ? 1 : 0), i = 2, t = 2;
            bool hasElement = i < end && t < g.Count && GenericSignature(p[i].ParameterType, "System.Func`2", sourceType, g[t]);
            var element = hasElement ? g[t++] : sourceType;
            if (hasElement)
            {
                i++;
            }

            var elementSequence = MakeContract(element, "System.Collections.Generic", "IEnumerable`1");
            bool hasResult = !dictionary && i < end && t < g.Count && GenericSignature(p[i].ParameterType, "System.Func`3", key, elementSequence, g[t]);
            if (hasResult) { i++; t++; }
            if (i != end || t != g.Count)
            {
                return false;
            }

            var groupType = new GenericInstanceType(new TypeReference("System.Linq", "IGrouping`2", method.Module, method.DeclaringType.Scope));
            groupType.GenericArguments.Add(key);
            groupType.GenericArguments.Add(element);
            if (!(dictionary ? GenericSignature(method.ReturnType, DictionaryName, key, element) :
                GenericSignature(method.ReturnType, EnumerableName, hasResult ? g[^1] : groupType)))
            {
                return false;
            }

            var input = args[0] ?? throw new ArgumentNullException("source");
            var source = LinqSource(vm, p[0].ParameterType, sourceType, input);
            var keySelector = Selector(args[1], "keySelector");
            var elementSelector = hasElement ? Selector(args[2], "elementSelector") : null;
            var resultSelector = hasResult ? Selector(args[end - 1], "resultSelector") : null;
            var comparer = hasComparer ? ResolveEqualityComparer(vm, key, p[^1].ParameterType, args[^1]) : new GuestKeyComparer(vm, key);
            object? Key(object? item) => CopyElement(vm, key, InvokeDelegate(vm, keySelector, [CopyElement(vm, sourceType, item)]));
            object? Value(object? item) => CopyElement(vm, element, elementSelector == null ? item :
                InvokeDelegate(vm, elementSelector, [CopyElement(vm, sourceType, item)]));
            var bounded = OrderingSource(vm, source, sourceType);
            if (dictionary)
            {
                var map = new BclDictionary(method.ReturnType, comparer, hasComparer ? args[^1] : null);
                foreach (var item in bounded)
                {
                    map.Items.Add(Key(item)!, Value(item));
                }

                result = map;
            }
            else
            {
                var groups = bounded.GroupBy(Key, Value, comparer).Select(items =>
                {
                    var group = new GuestGrouping(groupType, items);
                    return resultSelector == null ? group : InvokeDelegate(vm, resultSelector, [CopyElement(vm, key, items.Key), group]);
                });
                result = NewQuery(method.ReturnType, groups, input);
            }
            return true;
        }

        private static bool TryLinqSum(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            var output = method.ReturnType;
            bool nullable = ManagedVm.NullableElement(output) != null;
            var number = ManagedVm.NullableElement(output) ?? output;
            if (number.MetadataType is not (MetadataType.Int32 or MetadataType.Int64 or MetadataType.Single or MetadataType.Double) &&
                !(number.FullName == "System.Decimal" && ScalarPlatformType(number)))
            {
                return false;
            }

            var sourceType = method is GenericInstanceMethod { GenericArguments.Count: 1 } generic ? generic.GenericArguments[0] : output;
            bool projected = method is GenericInstanceMethod;
            if (args.Length != (projected ? 2 : 1) || !IsFrameworkGeneric(method.Parameters[0].ParameterType, EnumerableName, sourceType) ||
                projected && !GenericSignature(method.Parameters[1].ParameterType, "System.Func`2", sourceType, output))
            {
                return false;
            }

            var source = LinqSource(vm, method.Parameters[0].ParameterType, sourceType, args[0] ?? throw new ArgumentNullException("source"));
            var selector = projected ? Selector(args[1], "selector") : null;
            IEnumerable<object?> Values()
            {
                foreach (var item in source)
                {
                    vm.Tick();
                    yield return selector == null ? item : InvokeDelegate(vm, selector, [CopyElement(vm, sourceType, item)]);
                }
            }
            var values = Values();
            result = number.MetadataType switch
            {
                MetadataType.Int32 => nullable ? (object?)values.Cast<int?>().Sum() : values.Cast<int>().Sum(),
                MetadataType.Int64 => nullable ? (object?)values.Cast<long?>().Sum() : values.Cast<long>().Sum(),
                MetadataType.Single => nullable ? (object?)values.Cast<float?>().Sum() : values.Cast<float>().Sum(),
                MetadataType.Double => nullable ? (object?)values.Cast<double?>().Sum() : values.Cast<double>().Sum(),
                _ => nullable ? (object?)values.Cast<decimal?>().Sum() : values.Cast<decimal>().Sum()
            };
            return true;
        }
    }
}
