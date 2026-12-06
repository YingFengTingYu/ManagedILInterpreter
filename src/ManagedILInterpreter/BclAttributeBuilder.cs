using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record AttributeBuilderData(TypeReference Type, BclMethod Constructor, object?[] Arguments) : IFrameworkValue;

        internal static bool IsAttributeBuilderConstructor(MethodReference site) => site.HasThis && !site.ExplicitThis &&
            site.CallingConvention == MethodCallingConvention.Default && site is not MethodSpecification && !site.HasGenericParameters &&
            CapabilityType(site.DeclaringType, "System.Reflection.Emit.CustomAttributeBuilder", "System.Reflection.Emit.ILGeneration") &&
            CapabilityType(site.ReturnType, "System.Void") && site.Name == ".ctor" &&
            site.Parameters is [var constructor, { ParameterType: ArrayType { IsVector: true } arguments }] &&
            CapabilityType(constructor.ParameterType, "System.Reflection.ConstructorInfo", "System.Reflection") &&
            CapabilityType(arguments.ElementType, "System.Object");

        private static AttributeBuilderData BuildAttributeData(ManagedVm vm, MethodReference site, object?[] args)
        {
            ArgumentNullException.ThrowIfNull(args[0], "con");
            ArgumentNullException.ThrowIfNull(args[1], "constructorArgs");
            if (args[0] is not BclMethod { Metadata: { IsConstructor: true, IsStatic: false, IsPrivate: false } } ctor)
            {
                throw new ArgumentException("Invalid attribute constructor.", "con");
            }

            var values = (object?[])args[1]!;
            if (ctor.Metadata.Parameters.Count != values.Length)
            {
                throw new ArgumentException("Attribute constructor argument count differs from its signature.");
            }

            var generics = GenericContext.For(ctor.DeclaringType);
            for (int i = 0; i < values.Length; i++)
            {
                vm.Tick();
                var type = vm.ResolveType(ctor.Metadata.Parameters[i].ParameterType, generics);
                var value = values[i];
                if (value == null && type.IsValueType)
                {
                    throw new ArgumentNullException($"constructorArgs[{i}]");
                }
                if (!IsAttributeArgumentType(vm, type) || value != null &&
                    !vm.IsInstance(value, type, generics) && !IsAttributeEnumStorageValue(vm, type, value))
                {
                    throw new ArgumentException("Unsupported value in the attribute constructor arguments.");
                }
            }

            return new AttributeBuilderData(site.DeclaringType, ctor, (object?[])values.Clone());
        }

        private static bool IsAttributeEnumStorageValue(ManagedVm vm, TypeReference type, object value) =>
            (vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is { IsEnum: true } definition &&
            definition.Fields.FirstOrDefault(field => !field.IsStatic && field.Name == "value__") is { FieldType: var storage } &&
            vm.IsInstance(value, storage, GenericContext.Empty);

        private static bool IsAttributeArgumentType(ManagedVm vm, TypeReference type)
        {
            if (type is ArrayType { IsVector: true } array)
            {
                return IsAttributeArgumentType(vm, array.ElementType);
            }

            return type.MetadataType is MetadataType.Boolean or MetadataType.Char or MetadataType.Byte or MetadataType.SByte or
                MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Int64 or
                MetadataType.UInt64 or MetadataType.Single or MetadataType.Double or MetadataType.String or MetadataType.Object ||
                CapabilityType(type, "System.Type") || (vm.FindGuestType(type) ?? FrameworkTypeDefinition(type))?.IsEnum == true;
        }
    }
}
