using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Legacy guests reference this Mono icall using the metadata contract of mscorlib.
        private static bool HasMonoCore(ModuleDefinition module) =>
            module.TypeSystem.CoreLibrary is AssemblyNameReference { Name: "mscorlib" } core && PackageAssemblies.IsFramework(core);

        private static TypeReference ReflectedTokenType(ManagedVm vm, TypeReference token)
        {
            // A bare TypeRef token has a name and scope but carries no generic parameter rows.
            // Recover the known framework definition, including its parameter descriptors.
            if (token is not (TypeSpecification or GenericParameter) && token.FullName.Contains('`') &&
                PackageAssemblies.IsFramework(PackageAssemblies.Scope(token)) && vm.FindGuestType(token) == null)
            {
                if (FrameworkTypeDefinition(token) is { HasGenericParameters: true } definition)
                {
                    return definition;
                }
                if (!token.HasGenericParameters &&
                    NamedPlatformType(token.Module, token.FullName, false) is { HasGenericParameters: true } mapped)
                {
                    return mapped;
                }
            }

            return token;
        }

        private static TypeReference? CoreAssemblyType(ModuleDefinition module, string name, bool ignoreCase)
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (name.Equals("System.RuntimeTypeHandle", comparison))
            {
                return new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary, true);
            }

            if (name.Equals("System.RuntimeType", comparison))
            {
                return new TypeReference("System", "RuntimeType", module, module.TypeSystem.CoreLibrary);
            }

            return NamedPlatformType(module, name, ignoreCase);
        }

        private static bool TryMonoHandle(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is not (BclType or MappedMethod) || !site.HasThis || !ValidScalarSignature(site))
            {
                return false;
            }

            if (target is MappedMethod
                {
                    Site.FullName: "System.Boolean System.RuntimeTypeHandle::HasInstantiation(System.RuntimeType)",
                    IsPublic: false
                } mapped && HasMonoCore(mapped.Site.Module))
            {
                if (site.FullName != "System.Object System.Reflection.MethodBase::Invoke(System.Object,System.Object[])")
                {
                    return false;
                }

                var parameters = (object?[]?)args[1];
                if (parameters is not { Length: 1 })
                {
                    throw new TargetParameterCountException();
                }

                if (parameters[0] is null)
                {
                    throw new TargetInvocationException(new ArgumentNullException("type"));
                }

                if (parameters[0] is not BclType input)
                {
                    throw new ArgumentException("Expected a runtime type.");
                }

                var type = input.Metadata;
                result = type is GenericInstanceType || type is not (TypeSpecification or GenericParameter) &&
                    (vm.FindGuestType(type) ?? type).HasGenericParameters;
                return true;
            }
            if (target is not BclType descriptor)
            {
                return false;
            }

            if (site.FullName == "System.Type System.Object::GetType()")
            {
                result = new BclType(CoreAssemblyType(site.Module, "System.RuntimeType", false)!);
                return true;
            }
            if (site.DeclaringType.FullName != "System.Type" || descriptor.Metadata.FullName is not ("System.RuntimeType" or "System.RuntimeTypeHandle") ||
                descriptor.Metadata is TypeSpecification ||
                !ScalarPlatformType(descriptor.Metadata))
            {
                return false;
            }

            if (descriptor.Metadata.FullName == "System.RuntimeType")
            {
                switch (site.FullName)
                {
                    case "System.Boolean System.Type::get_IsPublic()": result = false; return true;
                    case "System.Boolean System.Type::get_IsNotPublic()": result = true; return true;
                    case "System.Type System.Type::get_BaseType()":
                        result = new BclType(HasMonoCore(descriptor.Metadata.Module) ? NamedPlatformType(site.Module, "System.Type", false)! :
                            new TypeReference("System.Reflection", "TypeInfo", site.Module, site.Module.TypeSystem.CoreLibrary)); return true;
                    case "System.Boolean System.Type::IsInstanceOfType(System.Object)": result = args[0] is BclType; return true;
                }
            }
            if (descriptor.Metadata.FullName != "System.RuntimeTypeHandle" ||
                site.FullName is not ("System.Reflection.MethodInfo System.Type::GetMethod(System.String)" or
                    "System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Reflection.BindingFlags)" or
                    "System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Type[])" or
                    "System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Type[],System.Reflection.ParameterModifier[])" or
                    "System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Reflection.BindingFlags,System.Type[])" or
                    "System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Reflection.BindingFlags,System.Reflection.Binder,System.Type[],System.Reflection.ParameterModifier[])" or
                    "System.Reflection.MethodInfo System.Type::GetMethod(System.String,System.Reflection.BindingFlags,System.Reflection.Binder,System.Reflection.CallingConventions,System.Type[],System.Reflection.ParameterModifier[])" or
                    "System.Reflection.MethodInfo[] System.Type::GetMethods()" or
                    "System.Reflection.MethodInfo[] System.Type::GetMethods(System.Reflection.BindingFlags)"))
            {
                return false;
            }

            var query = MemberLookup.From(site, args);
            if (query == null || site.Name == "GetMethod" && !string.Equals(query.Name, "HasInstantiation", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            MappedMethod? candidate = null;
            if (HasMonoCore(site.Module) && HasMonoCore(descriptor.Metadata.Module) &&
                query.GenericArity is null or 0 && query.Accept("HasInstantiation", false, false, true, false))
            {
                var runtimeType = CoreAssemblyType(site.Module, "System.RuntimeType", false)!;
                var member = new MethodReference("HasInstantiation", site.Module.TypeSystem.Boolean, descriptor.Metadata);
                member.Parameters.Add(new ParameterDefinition("type", 0, runtimeType));
                if (query.AcceptParameters(vm, member, GenericContext.Empty))
                {
                    candidate = new MappedMethod(member, descriptor.Metadata, IsVirtual: false, IsPublic: false);
                }
            }
            if (site.Name == "GetMethods")
            {
                var methods = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, candidate == null ? 0 : 1);
                if (candidate != null)
                {
                    methods.SetValue(candidate, 0);
                }

                result = methods;
            }
            else
            {
                result = !query.HasSignature || candidate == null ? candidate : SelectLookupMember(vm, site, query, [candidate]);
            }

            return true;
        }
    }
}
