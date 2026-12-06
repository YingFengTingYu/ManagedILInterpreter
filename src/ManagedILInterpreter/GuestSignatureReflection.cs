using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal sealed class ModifiedSignature(TypeReference raw, GenericContext context)
        {
            internal TypeReference Raw => raw;
            internal GenericContext Context => context;
            private Dictionary<int, BclType>? children;

            internal BclType Child(ManagedVm vm, int index, TypeReference signature)
            {
                children ??= [];
                if (!children.TryGetValue(index, out var type))
                {
                    type = ModifiedType(vm, signature, context);
                    children.Add(index, type);
                }
                return type;
            }
        }

        private static BclType ModifiedType(ManagedVm vm, TypeReference raw, GenericContext context) =>
            new(vm.ResolveType(raw, context)) { Signature = new(raw, context) };

        private static bool UnmanagedFunctionPointer(FunctionPointerType pointer) => pointer.CallingConvention is
            MethodCallingConvention.C or MethodCallingConvention.StdCall or MethodCallingConvention.ThisCall or
            MethodCallingConvention.FastCall or MethodCallingConvention.Unmanaged;

        private static string ModifiedTypeName(TypeReference type) => type switch
        {
            FunctionPointerType => "ModifiedFunctionPointerType",
            GenericInstanceType => "ModifiedGenericType",
            ArrayType or ByReferenceType or PointerType => "ModifiedHasElementType",
            _ => "ModifiedType"
        };

        private static bool TrySignatureReflection(ManagedVm vm, MethodReference site, BclType type, object?[] args, out object? result)
        {
            result = null;
            if (!site.HasThis) return false;
            var modified = type.Signature;
            if (modified != null && site.DeclaringType.FullName is "System.Type" or "System.Reflection.MemberInfo" or "System.Object" &&
                site.Name is "Equals" or "GetHashCode" or "get_TypeHandle" or "get_MetadataToken" or "get_BaseType" or
                    "get_DeclaringType" or "get_ReflectedType" or "GetInterfaces" or "GetInterface" or "GetFields" or
                    "GetField" or "GetMethods" or "GetMethod" or "GetConstructors" or "GetConstructor" or "GetEvent" or
                    "GetEvents" or "GetProperty" or "GetProperties" or "GetNestedType" or "GetNestedTypes" or
                    "GetMember" or "GetMembers" or "GetMemberWithSameMetadataDefinitionAs" or "InvokeMember")
                throw new NotSupportedException("This operation is unavailable for modified types.");
            if (site.Name == "Equals" && CapabilityType(site.DeclaringType, "System.Type") && ValidScalarSignature(site) &&
                site.ReturnType.MetadataType == MetadataType.Boolean && site.Parameters is [var argument] &&
                CapabilityType(argument.ParameterType, "System.Type") && args is [var other])
            {
                result = other is BclType descriptor && ReflectionKey(type.Metadata) == ReflectionKey(descriptor.Metadata);
                return true;
            }
            if (args.Length != 0 || site.Parameters.Count != 0 || !ValidScalarSignature(site)) return false;
            if (type.Metadata is FunctionPointerType && site.Name == "get_Name" && site.ReturnType.MetadataType == MetadataType.String &&
                site.DeclaringType.FullName is "System.Reflection.MemberInfo" or "System.Type")
            {
                result = string.Empty; return true;
            }
            if (!CapabilityType(site.DeclaringType, "System.Type")) return false;
            if (site.Name == "get_UnderlyingSystemType" && CapabilityType(site.ReturnType, "System.Type"))
            {
                result = modified == null ? type : new BclType(type.Metadata);
                return true;
            }

            var pointer = type.Metadata as FunctionPointerType;
            switch (site.Name)
            {
                case "get_IsFunctionPointer" when site.ReturnType.MetadataType == MetadataType.Boolean:
                    result = pointer != null; return true;
                case "get_IsUnmanagedFunctionPointer" when site.ReturnType.MetadataType == MetadataType.Boolean:
                    result = pointer != null && UnmanagedFunctionPointer(pointer); return true;
                case "GetFunctionPointerReturnType" when CapabilityType(site.ReturnType, "System.Type"):
                    if (pointer == null) throw new InvalidOperationException("A function pointer type is required.");
                    result = modified == null ? new BclType(pointer.ReturnType) :
                        modified.Child(vm, -1, ((FunctionPointerType)UnmodifiedSignature(modified.Raw)).ReturnType);
                    return true;
                case "GetElementType" when modified != null && type.Metadata is ArrayType or ByReferenceType or PointerType &&
                    CapabilityType(site.ReturnType, "System.Type"):
                    var raw = UnmodifiedSignature(modified.Raw);
                    // A substituted parameter can supply the entire compound type.
                    var compound = raw as TypeSpecification ?? (TypeSpecification)type.Metadata;
                    result = modified.Child(vm, -1, compound.ElementType); return true;
            }
            if (site.ReturnType is not ArrayType { IsVector: true } array || !CapabilityType(array.ElementType, "System.Type")) return false;
            switch (site.Name)
            {
                case "GetFunctionPointerParameterTypes":
                    if (pointer == null) throw new InvalidOperationException("A function pointer type is required.");
                    if (modified == null) { result = TypeArray(vm, site, pointer.Parameters.Select(p => p.ParameterType)); return true; }
                    var signature = (FunctionPointerType)UnmodifiedSignature(modified.Raw);
                    result = ModifiedChildren(vm, array.ElementType, modified, signature.Parameters.Select(p => p.ParameterType)); return true;
                case "GetFunctionPointerCallingConventions":
                    if (pointer == null) throw new InvalidOperationException("A function pointer type is required.");
                    result = TypeArray(vm, site, modified == null ? [] : FunctionPointerConventions(vm, modified)); return true;
                case "GetOptionalCustomModifiers" or "GetRequiredCustomModifiers":
                    result = TypeArray(vm, array.ElementType, modified == null ? [] : SignatureModifiers(vm, modified.Raw, modified.Context,
                        site.Name == "GetRequiredCustomModifiers"), shareEmpty: modified == null); return true;
                case "GetGenericArguments" when modified != null && type.Metadata is GenericInstanceType instance:
                    var generic = UnmodifiedSignature(modified.Raw) as GenericInstanceType ?? instance;
                    result = ModifiedChildren(vm, array.ElementType, modified, generic.GenericArguments); return true;
                default: return false;
            }
        }

        private static Array ModifiedChildren(ManagedVm vm, TypeReference element, ModifiedSignature signature, IEnumerable<TypeReference> types)
        {
            var children = types.ToArray();
            var result = vm.NewArray(element, GenericContext.Empty, children.Length);
            for (int i = 0; i < children.Length; i++) result.SetValue(signature.Child(vm, i, children[i]), i);
            return result;
        }

        private static TypeReference UnmodifiedSignature(TypeReference type)
        {
            while (type is IModifierType modifier) type = modifier.ElementType;
            return type;
        }

        private static List<TypeReference> SignatureModifiers(ManagedVm vm, TypeReference signature, GenericContext context, bool required)
        {
            var modifiers = new List<TypeReference>();
            while (signature is IModifierType modifier)
            {
                if ((signature is RequiredModifierType) == required) modifiers.Add(vm.ResolveType(modifier.ModifierType, context));
                signature = modifier.ElementType;
            }
            // Cecil traverses from the outside of the signature; reflection exposes the innermost modifier first.
            modifiers.Reverse();
            return modifiers;
        }

        private static IEnumerable<TypeReference> FunctionPointerConventions(ManagedVm vm, ModifiedSignature signature)
        {
            var pointer = (FunctionPointerType)UnmodifiedSignature(signature.Raw);
            string? name = pointer.CallingConvention switch
            {
                MethodCallingConvention.C => "CallConvCdecl",
                MethodCallingConvention.StdCall => "CallConvStdcall",
                MethodCallingConvention.ThisCall => "CallConvThiscall",
                MethodCallingConvention.FastCall => "CallConvFastcall",
                _ => null
            };
            const string prefix = "System.Runtime.CompilerServices.";
            if (name != null) return [Catalog.Value.Find("System.Private.CoreLib", prefix + name)!];
            return pointer.CallingConvention == MethodCallingConvention.Unmanaged ?
                SignatureModifiers(vm, pointer.ReturnType, signature.Context, false)
                    .Where(t => t.FullName.StartsWith(prefix + "CallConv", StringComparison.Ordinal)) : [];
        }
    }
}
