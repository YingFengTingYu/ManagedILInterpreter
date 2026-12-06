using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool CreateCollection(ManagedVm vm, MethodReference site, object?[] args, out object? result)
        {
            result = null;
            if (site.Name != ".ctor" || site.DeclaringType is not GenericInstanceType type)
            {
                return false;
            }

            var key = type.GenericArguments[0];
            bool list = OpenName(type) == ListName;
            var parameters = site.Parameters;
            bool hasComparer = !list && args.Length > 0 && IsFrameworkGeneric(parameters[^1].ParameterType, EqualityInterface, key);
            int inputs = args.Length - (hasComparer ? 1 : 0);
            if (inputs > 1)
            {
                return false;
            }

            int capacity = 0;
            IEnumerable<object?>? source = null;
            if (inputs == 1)
            {
                if (parameters[0].ParameterType.MetadataType == MetadataType.Int32)
                {
                    capacity = (int)args[0]!;
                    CheckLength(capacity);
                }
                else
                {
                    var element = list ? key : PairType(type);
                    var contract = MakeContract(element, "System.Collections.Generic", "IEnumerable`1");
                    if (!Matches(parameters[0].ParameterType, contract) && (list ||
                        OpenName(parameters[0].ParameterType) != "System.Collections.Generic.IDictionary`2"))
                    {
                        return false;
                    }

                    if (args[0] is null)
                    {
                        throw new ArgumentNullException(list ? "collection" : "dictionary");
                    }

                    source = LinqSource(vm, contract, element, args[0]!);
                }
            }
            if (list)
            {
                var storage = new BclList(type);
                storage.Items.Capacity = capacity;
                if (source != null)
                {
                    foreach (var entry in source)
                    {
                        vm.Tick();
                        CheckLength(storage.Items.Count + 1);
                        storage.Items.Add(CopyElement(vm, key, entry));
                    }
                }

                result = storage;
            }
            else
            {
                var comparer = hasComparer ? args[^1] : null;
                var equality = hasComparer ? ResolveEqualityComparer(vm, key, parameters[^1].ParameterType, comparer) : new GuestKeyComparer(vm, key);
                var map = new BclDictionary(type, equality, comparer);
                map.Items.EnsureCapacity(capacity);
                if (source != null)
                {
                    foreach (var item in source)
                    {
                        vm.Tick();
                        CheckLength(map.Items.Count + 1);
                        var entry = (BclPair)item!;
                        map.Items.Add(CopyElement(vm, key, entry.Key)!, CopyElement(vm, type.GenericArguments[1], entry.Value));
                    }
                }

                result = map;
            }
            return true;
        }

        private static GenericInstanceType PairType(GenericInstanceType dictionary)
        {
            var module = dictionary.Module;
            var type = new GenericInstanceType(new TypeReference("System.Collections.Generic", "KeyValuePair`2", module, module.TypeSystem.CoreLibrary, true));
            foreach (var argument in dictionary.GenericArguments)
            {
                type.GenericArguments.Add(argument);
            }

            return type;
        }
    }
}
