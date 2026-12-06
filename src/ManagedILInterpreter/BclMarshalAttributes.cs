using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string MarshalAsAttributeName = "System.Runtime.InteropServices.MarshalAsAttribute";
        private const string UnmanagedTypeName = "System.Runtime.InteropServices.UnmanagedType";

        private sealed record GuestMarshalAsAttribute(TypeReference Type, int Value) : IFrameworkValue;

        internal static bool IsMarshalAsValueGetter(MethodReference site) => site.HasThis && !site.ExplicitThis &&
            !site.HasGenericParameters && site is not MethodSpecification && site.CallingConvention == MethodCallingConvention.Default &&
            site.Name == "get_Value" && site.Parameters.Count == 0 &&
            CapabilityType(site.DeclaringType, MarshalAsAttributeName, "System.Runtime.InteropServices") &&
            CapabilityType(site.ReturnType, UnmanagedTypeName, "System.Runtime.InteropServices");

        private static bool TryMarshalAsValue(MethodReference site, object? target, out object? result)
        {
            if (target is GuestMarshalAsAttribute attribute && IsMarshalAsValueGetter(site) && Matches(attribute.Type, site.DeclaringType))
            {
                result = attribute.Value;
                return true;
            }
            result = null;
            return false;
        }

        private static CustomAttribute? MarshalAsAttributeFor(Mono.Cecil.ICustomAttributeProvider provider)
        {
            if (provider is not IMarshalInfoProvider { HasMarshalInfo: true } marshaled) return null;
            var module = provider switch
            {
                FieldDefinition field => field.Module,
                ParameterDefinition { Method: MethodReference method } => method.Module,
                MethodReturnType { Method: MethodReference method } => method.Module,
                _ => null
            };
            if (module == null) return null;

            const string interop = "System.Runtime.InteropServices";
            var owner = new TypeReference(interop, "MarshalAsAttribute", module, module.TypeSystem.CoreLibrary);
            var unmanagedType = new TypeReference(interop, "UnmanagedType", module, module.TypeSystem.CoreLibrary, true);
            var ctor = new MethodReference(".ctor", module.TypeSystem.Void, owner) { HasThis = true };
            ctor.Parameters.Add(new ParameterDefinition(unmanagedType));
            var synthetic = new CustomAttribute(ctor);
            synthetic.ConstructorArguments.Add(new CustomAttributeArgument(unmanagedType, (int)marshaled.MarshalInfo.NativeType));
            return synthetic;
        }
    }
}
