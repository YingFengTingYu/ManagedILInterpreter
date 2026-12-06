using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsMarshalLayout(MethodReference method)
        {
            if (method.DeclaringType.FullName != "System.Runtime.InteropServices.Marshal" || method.DeclaringType is TypeSpecification ||
                !PackageAssemblies.IsFramework(PackageAssemblies.Scope(method.DeclaringType)) || method.HasThis || method.ExplicitThis ||
                method.CallingConvention is not (MethodCallingConvention.Default or MethodCallingConvention.Generic) || !ScalarPlatformType(method.ReturnType))
            {
                return false;
            }

            if (method.Name == "OffsetOf" && method.ReturnType.MetadataType == MetadataType.IntPtr)
            {
                if (!method.Parameters.All(parameter => ScalarPlatformType(parameter.ParameterType)))
                {
                    return false;
                }

                return method is GenericInstanceMethod { GenericArguments.Count: 1, ElementMethod.GenericParameters.Count: 1 }
                                    ? method.Parameters is [{ ParameterType.MetadataType: MetadataType.String }]
                                    : method is not MethodSpecification && !method.HasGenericParameters && method.Parameters is
                                        [{ ParameterType.FullName: "System.Type" }, { ParameterType.MetadataType: MetadataType.String }];
            }

            if (method.Name != "SizeOf" || method.ReturnType.MetadataType != MetadataType.Int32)
            {
                return false;
            }

            if (method is GenericInstanceMethod { GenericArguments.Count: 1 } generic)
            {
                return method.Parameters.Count == 0 || method.Parameters.Count == 1 &&
                                (method.Parameters[0].ParameterType is GenericParameter { Position: 0, Type: GenericParameterType.Method } ||
                                 Matches(method.Parameters[0].ParameterType, generic.GenericArguments[0]));
            }

            return method.Parameters is [{ ParameterType.FullName: "System.Type" or "System.Object" }];
        }

        private static object MarshalLayout(ManagedVm vm, MethodReference method, object?[] args)
        {
            if (method.Name == "OffsetOf")
            {
                var type = method is GenericInstanceMethod closed ? closed.GenericArguments[0] :
                    (args[0] as BclType ?? throw new ArgumentNullException("t")).Metadata;
                return vm.MarshaledOffset(type, (string?)args[^1] ?? throw new ArgumentNullException("fieldName"));
            }
            if (method is GenericInstanceMethod generic && args.Length == 0)
            {
                return vm.MarshaledSize(generic.GenericArguments[0]);
            }

            ArgumentNullException.ThrowIfNull(args[0]);
            if (method is not GenericInstanceMethod && method.Parameters[0].ParameterType.FullName == "System.Type")
            {
                return vm.MarshaledSize(((BclType)args[0]!).Metadata);
            }

            return vm.MarshaledSize(RuntimeTypeOf(vm, method.Module, args[0]) ??
                            throw new VmFaultException("Unsupported marshaled value."));
        }
    }
}
