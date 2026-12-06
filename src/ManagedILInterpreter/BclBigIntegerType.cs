using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string BigIntegerName = "System.Numerics.BigInteger";
        private const string BigIntegerAssembly = "System.Runtime.Numerics";

        internal static TypeDefinition BigIntegerType =>
            Catalog.Value.FindExported(BigIntegerAssembly, BigIntegerName)!;

        internal static bool IsBigIntegerType(TypeReference type) =>
            BigIntegerDefinition(type) != null;

        // Use the catalog's forwarders so a reference scoped to an unrelated facade
        // cannot acquire the intrinsic's identity by sharing the namespace and name.
        private static TypeDefinition? BigIntegerDefinition(TypeReference type)
        {
            if (type is TypeSpecification or GenericParameter || type.FullName != BigIntegerName)
            {
                return null;
            }
            if (type is TypeDefinition definition)
            {
                return definition == BigIntegerType ? definition : null;
            }

            var scope = PackageAssemblies.Scope(type);
            return PackageAssemblies.IsFramework(scope) &&
                Catalog.Value.FindExportedFromScope(scope, BigIntegerName) == BigIntegerType
                ? BigIntegerType : null;
        }

        private sealed partial class FrameworkCatalog
        {
            internal TypeDefinition? FindExportedFromScope(AssemblyNameReference scope, string name)
            {
                if (!assemblies.TryGetValue(scope.Name, out var origin) ||
                    !string.IsNullOrEmpty(scope.Culture) ||
                    !scope.PublicKeyToken.AsSpan().SequenceEqual(origin.Name.PublicKeyToken))
                {
                    return null;
                }

                return FindExported(scope.Name, name);
            }
        }
    }
}
