using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        // All array shapes inherit the non-generic interface implementations from System.Array.
        // The reflection descriptor still uses the requested array type as ReflectedType.
        private static TypeReference FrameworkMappingReceiver(TypeReference runtime) =>
            runtime is ArrayType ? FrameworkType(runtime, "System.Array") : runtime;

        // The CLR checks whether the vector implements the contract before rejecting its map.
        private bool HasGenericArrayInterfaceMap(TypeReference runtime, TypeReference contract) =>
            runtime is ArrayType { IsVector: true } array && array.ElementType is not (PointerType or FunctionPointerType) &&
            contract is GenericInstanceType { GenericArguments.Count: 1 } generic && IsArrayAdapterContract(generic) &&
            ArrayElementCompatible(array.ElementType, generic.GenericArguments[0], frameworkMetadata: true);

        private static bool IsArrayAdapterContract(GenericInstanceType contract) =>
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(contract)) && contract.ElementType.FullName is
                Collections + "IList`1" or Collections + "ICollection`1" or Collections + "IEnumerable`1" or
                Collections + "IReadOnlyList`1" or Collections + "IReadOnlyCollection`1";

        private TypeReference ArrayMapElementType(TypeReference element)
        {
            var definition = HierarchyDefinition(element, frameworkMetadata: true);
            var storage = definition is { IsEnum: true } ? EnumStorage(definition) : element;
            return storage.MetadataType == MetadataType.UIntPtr ? storage.Module.TypeSystem.IntPtr : storage;
        }
    }
}
