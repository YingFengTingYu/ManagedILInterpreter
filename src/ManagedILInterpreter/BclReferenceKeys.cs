using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal ManagedBcl.ReferenceKeys? ReferenceComparer;
    }

    internal static partial class ManagedBcl
    {
        private const string ReferenceKeysName = "System.Collections.Generic.ReferenceEqualityComparer";
        internal sealed record ReferenceKeys(TypeReference Type) : IFrameworkValue;

        private static bool TryReferenceKeys(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (site.ExplicitThis || site.HasGenericParameters || site.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            var owner = OpenName(site.DeclaringType);
            if (owner == ReferenceKeysName && site.Name == "get_Instance" && !site.HasThis && site.Parameters.Count == 0 &&
                Matches(site.ReturnType, site.DeclaringType))
            {
                result = vm.ReferenceComparer ??= new ReferenceKeys(site.DeclaringType);
                return true;
            }
            if (!site.HasThis || target is not ReferenceKeys keys || owner is not (ReferenceKeysName or EqualityInterface or "System.Collections.IEqualityComparer") ||
                !vm.IsGuestAssignable(keys.Type, site.DeclaringType))
            {
                return false;
            }

            var element = site.DeclaringType is GenericInstanceType argsType ? argsType.GenericArguments[0] : site.DeclaringType.Module.TypeSystem.Object;
            if (site.Parameters.Any(p => !Matches(p.ParameterType, element)))
            {
                return false;
            }

            switch (site.Name, args.Length, site.ReturnType.MetadataType)
            {
                case ("Equals", 2, MetadataType.Boolean): result = ReferenceEquals(args[0], args[1]); return true;
                case ("GetHashCode", 1, MetadataType.Int32): result = RuntimeHelpers.GetHashCode(args[0]); return true;
                default: return false;
            }
        }
    }
}
