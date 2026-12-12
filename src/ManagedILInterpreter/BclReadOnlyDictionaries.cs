using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string ReadOnlyDictionaryName = "System.Collections.ObjectModel.ReadOnlyDictionary`2";
        private const string GenericDictionaryInterface = "System.Collections.Generic.IDictionary`2";
        private const string ReadOnlyDictionaryInterface = "System.Collections.Generic.IReadOnlyDictionary`2";
        private const string UntypedDictionaryInterface = "System.Collections.IDictionary";
        private static readonly ConditionalWeakTable<ManagedVm, ManagedVm.AssemblyTypeCache<string, ReadOnlyDictionaryValue>> EmptyDictionaries = new();

        private sealed class ReadOnlyDictionaryValue(GenericInstanceType type, GenericInstanceType contract, object backing) : IFrameworkValue
        {
            public TypeReference Type => type;
            public GenericInstanceType Contract => contract;
            public object Backing => backing;
        }

        private static bool TryReadOnlyDictionary(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (method.ExplicitThis || method.HasGenericParameters || method.CallingConvention != MethodCallingConvention.Default ||
                !PackageAssemblies.IsFramework(PackageAssemblies.Scope(method.DeclaringType)))
            {
                return false;
            }

            string owner = OpenName(method.DeclaringType);
            if (!method.HasThis)
            {
                if (construct || owner != ReadOnlyDictionaryName || method.Name != "get_Empty" ||
                    method.Parameters.Count != 0 || method is MethodSpecification ||
                    !Matches(method.ReturnType, method.DeclaringType) ||
                    CacheFrameworkDescriptor(method.DeclaringType) is not GenericInstanceType { GenericArguments.Count: 2 } empty)
                    return false;
                var cache = EmptyDictionaries.GetOrCreateValue(vm).For(empty);
                var id = ManagedVm.TypeKey(empty);
                if (!cache.TryGetValue(id, out var singleton))
                {
                    GenericInstanceType Map(string name) => new(new TypeReference("System.Collections.Generic", name,
                        empty.Module, empty.Module.TypeSystem.CoreLibrary))
                        { GenericArguments = { empty.GenericArguments[0], empty.GenericArguments[1] } };
                    var map = new BclDictionary(Map("Dictionary`2"), new GuestKeyComparer(vm, empty.GenericArguments[0]), null);
                    singleton = new ReadOnlyDictionaryValue(empty, Map("IDictionary`2"), map);
                    cache.Add(id, singleton);
                }
                result = singleton;
                return true;
            }
            if (construct && owner == ReadOnlyDictionaryName &&
                method.DeclaringType is GenericInstanceType { GenericArguments.Count: 2 } type && method.Name == ".ctor" &&
                method.ReturnType.MetadataType == MetadataType.Void && method.Parameters is [{ ParameterType: GenericInstanceType contract }] &&
                OpenName(contract) == GenericDictionaryInterface && PackageAssemblies.IsFramework(PackageAssemblies.Scope(contract)) &&
                contract.GenericArguments.Count == 2 &&
                Matches(contract.GenericArguments[0], type.GenericArguments[0]) && Matches(contract.GenericArguments[1], type.GenericArguments[1]))
            {
                var backing = args[0] ?? throw new ArgumentNullException("dictionary");
                if (!vm.IsInstance(backing, contract, GenericContext.Empty)) throw new InvalidCastException();
                result = new ReadOnlyDictionaryValue(type, contract, backing);
                return true;
            }

            if (target is not ReadOnlyDictionaryValue dictionary || !vm.IsGuestAssignable(dictionary.Type, method.DeclaringType))
            {
                return false;
            }

            var key = dictionary.Contract.GenericArguments[0];
            var value = dictionary.Contract.GenericArguments[1];
            var pair = PairType(dictionary.Contract);
            var parameters = method.Parameters;
            var returns = method.ReturnType;
            bool writable = owner == GenericDictionaryInterface;
            bool keyed = writable || owner is ReadOnlyDictionaryName or ReadOnlyDictionaryInterface;
            bool pairCollection = owner == CollectionName;
            bool untyped = owner == UntypedDictionaryInterface;
            var argumentKey = untyped ? key.Module.TypeSystem.Object : key;
            var argumentValue = untyped ? value.Module.TypeSystem.Object : value;
            switch (method.Name, parameters.Count)
            {
                case ("get_Count", 0) when (owner == ReadOnlyDictionaryName ||
                    owner is CollectionName or ReadOnlyCollectionName or UntypedCollectionInterface) && returns.MetadataType == MetadataType.Int32:
                    return ReadFrom(MakeContract(pair, "System.Collections.Generic", "ICollection`1"), out result);
                case ("get_Item", 1) when keyed && Matches(parameters[0].ParameterType, key) && Matches(returns, value):
                case ("ContainsKey", 1) when keyed && Matches(parameters[0].ParameterType, key) && returns.MetadataType == MetadataType.Boolean:
                case ("TryGetValue", 2) when keyed && Matches(parameters[0].ParameterType, key) && returns.MetadataType == MetadataType.Boolean &&
                    parameters[1].ParameterType is ByReferenceType reference && Matches(reference.ElementType, value):
                    return ReadFrom(dictionary.Contract, out result);
                case ("GetEnumerator", 0) when owner is ReadOnlyDictionaryName or EnumerableName && IsFrameworkGeneric(returns, EnumeratorName, pair):
                    return ReadFrom(MakeContract(pair, "System.Collections.Generic", "IEnumerable`1"), out result);
                case ("GetEnumerator", 0) when owner == UntypedEnumerableInterface && returns.FullName == UntypedEnumeratorInterface:
                    return ReadFrom(method.DeclaringType, out result);
                case ("get_IsReadOnly", 0) when (pairCollection || untyped) && returns.MetadataType == MetadataType.Boolean:
                case ("get_IsFixedSize", 0) when untyped && returns.MetadataType == MetadataType.Boolean:
                    result = true; return true;
                case ("set_Item" or "Add", 2) when (writable || untyped) && returns.MetadataType == MetadataType.Void &&
                    Matches(parameters[0].ParameterType, argumentKey) && Matches(parameters[1].ParameterType, argumentValue):
                case ("Remove", 1) when (writable && returns.MetadataType == MetadataType.Boolean || untyped && returns.MetadataType == MetadataType.Void) &&
                    Matches(parameters[0].ParameterType, argumentKey):
                case ("Add", 1) when pairCollection && returns.MetadataType == MetadataType.Void && Matches(parameters[0].ParameterType, pair):
                case ("Remove", 1) when pairCollection && returns.MetadataType == MetadataType.Boolean && Matches(parameters[0].ParameterType, pair):
                case ("Clear", 0) when (pairCollection || untyped) && returns.MetadataType == MetadataType.Void:
                    throw new NotSupportedException("Collection is read-only.");
                default: return false;
            }

            bool ReadFrom(TypeReference backingOwner, out object? returned)
            {
                var call = KeyMethod(backingOwner, method.Name, returns);
                foreach (var parameter in parameters) call.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                returned = vm.Call(call, GenericContext.Empty, dictionary.Backing, args, true);
                return true;
            }
        }
    }
}
