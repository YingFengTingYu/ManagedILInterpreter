using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string TypeInfoName = "System.Reflection.TypeInfo";
        private const string ReflectableTypeName = "System.Reflection.IReflectableType";
        private const BindingFlags DeclaredTypeMembers = BindingFlags.DeclaredOnly | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        internal static bool IsTypeDescriptorGetType(MethodReference site) => site.HasThis && ValidScalarSignature(site) &&
            site.FullName == "System.Type System.Type::GetType()" && ReflectionType(site.DeclaringType, "System.Type") &&
            ReflectionType(site.ReturnType, "System.Type");

        private static bool TryTypeInfo(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!ValidScalarSignature(site)) return false;

            if (site.Name == "GetTypeInfo" && !site.HasThis && ReflectionType(site.DeclaringType, "System.Reflection.IntrospectionExtensions") &&
                ReflectionType(site.ReturnType, TypeInfoName) && site.Parameters is [var parameter] &&
                ReflectionType(parameter.ParameterType, "System.Type"))
            {
                var type = args[0] ?? throw new ArgumentNullException("type");
                if (type is BclType)
                {
                    result = type;
                }
                else
                {
                    var contract = new TypeReference("System.Reflection", "IReflectableType", site.Module, site.Module.TypeSystem.CoreLibrary);
                    if (vm.IsInstance(type, contract, GenericContext.Empty))
                    {
                        var getTypeInfo = new MethodReference(site.Name, site.ReturnType, contract) { HasThis = true };
                        result = vm.Call(getTypeInfo, GenericContext.Empty, type, [], virtualCall: true);
                    }
                }
                return true;
            }

            if (target is not BclType descriptor || !site.HasThis) return false;

            if (ReflectionType(site.DeclaringType, ReflectableTypeName) && site.Name == "GetTypeInfo" &&
                site.Parameters.Count == 0 && ReflectionType(site.ReturnType, TypeInfoName))
            {
                result = descriptor;
                return true;
            }
            if (!ReflectionType(site.DeclaringType, TypeInfoName)) return false;

            var typeMetadata = descriptor.Metadata;
            switch (site.Name)
            {
                case "AsType" when site.Parameters.Count == 0 && ReflectionType(site.ReturnType, "System.Type"):
                    result = descriptor;
                    return true;
                case "get_GenericTypeParameters" when site.Parameters.Count == 0 &&
                    site.ReturnType is ArrayType { IsVector: true } array && ReflectionType(array.ElementType, "System.Type"):
                    result = TypeArray(vm, site, typeMetadata is TypeSpecification or GenericParameter ? [] :
                        (TypeDeclaration(vm, typeMetadata) ?? typeMetadata).GenericParameters);
                    return true;
                case "get_ImplementedInterfaces" when site.Parameters.Count == 0 && ReflectionEnumerable(site.ReturnType, "System.Type") is { } contract:
                    result = TypeArray(vm, contract.GenericArguments[0], vm.ReflectedInterfaces(typeMetadata));
                    return true;
                case "IsAssignableFrom" when site.Parameters is [var other] && ReflectionType(other.ParameterType, TypeInfoName) &&
                    ReflectionType(site.ReturnType, "System.Boolean"):
                    result = args[0] is BclType candidate && vm.IsGuestAssignable(candidate.Metadata, typeMetadata, frameworkMetadata: true);
                    return true;
                default:
                    return TryDeclaredTypeMember(vm, site, typeMetadata, args, out result);
            }
        }

        private static bool ReflectionType(TypeReference reference, string name) => CapabilityType(reference, name, "System.Reflection");

        private static GenericInstanceType? ReflectionEnumerable(TypeReference type, string element) =>
            type is GenericInstanceType { GenericArguments.Count: 1 } sequence && CapabilityType(sequence.ElementType, EnumerableName) &&
            ReflectionType(sequence.GenericArguments[0], element) ? sequence : null;

        private static bool TryDeclaredTypeMember(ManagedVm vm, MethodReference site, TypeReference type, object?[] args, out object? result)
        {
            result = null;
            var (operation, member) = site.Name switch
            {
                "get_DeclaredConstructors" => ("GetConstructors", "ConstructorInfo"),
                "get_DeclaredEvents" => ("GetEvents", "EventInfo"),
                "get_DeclaredFields" => ("GetFields", "FieldInfo"),
                "get_DeclaredMembers" => ("GetMembers", "MemberInfo"),
                "get_DeclaredMethods" or "GetDeclaredMethods" => ("GetMethods", "MethodInfo"),
                "get_DeclaredNestedTypes" => ("GetNestedTypes", "TypeInfo"),
                "get_DeclaredProperties" => ("GetProperties", "PropertyInfo"),
                "GetDeclaredEvent" => ("GetEvent", "EventInfo"),
                "GetDeclaredField" => ("GetField", "FieldInfo"),
                "GetDeclaredMethod" => ("GetMethod", "MethodInfo"),
                "GetDeclaredNestedType" => ("GetNestedType", "TypeInfo"),
                "GetDeclaredProperty" => ("GetProperty", "PropertyInfo"),
                _ => (null, null)
            };
            if (operation == null) return false;

            bool namedMethods = site.Name == "GetDeclaredMethods";
            bool getter = site.Name.StartsWith("get_", StringComparison.Ordinal);
            if (getter ? site.Parameters.Count != 0 : site.Parameters is not [var parameter] ||
                !ReflectionType(parameter.ParameterType, "System.String")) return false;

            string memberName = "System.Reflection." + member;
            var sequence = ReflectionEnumerable(site.ReturnType, memberName);
            if (getter || namedMethods ? sequence == null : !ReflectionType(site.ReturnType, memberName)) return false;

            var module = site.Module;
            var core = module.TypeSystem.CoreLibrary;
            var memberType = sequence?.GenericArguments[0] ?? site.ReturnType;
            var systemType = new TypeReference("System", "Type", module, core);
            var lookupType = operation == "GetNestedType" ? systemType : memberType;
            bool single = !getter && !namedMethods;
            var query = new MethodReference(operation, single ? lookupType : new ArrayType(lookupType), systemType) { HasThis = true };
            if (single) query.Parameters.Add(new ParameterDefinition("name", Mono.Cecil.ParameterAttributes.None, module.TypeSystem.String));
            query.Parameters.Add(new ParameterDefinition(new TypeReference("System.Reflection", "BindingFlags", module, core, true)));
            var lookupArgs = single ? [args[0] ?? throw new ArgumentNullException(operation == "GetNestedType" ? "fullname" : "name"), (int)DeclaredTypeMembers]
                : new object?[] { (int)DeclaredTypeMembers };

            if (namedMethods || operation == "GetNestedTypes")
            {
                string iteratorName = namedMethods ? "<GetDeclaredMethods>d__10" : "<get_DeclaredNestedTypes>d__22";
                TypeReference iterator = FrameworkTypeDefinition(site.DeclaringType)?.NestedTypes.FirstOrDefault(x => x.Name == iteratorName)
                    ?? new TypeReference("", iteratorName, module, core) { DeclaringType = site.DeclaringType };
                result = new LinqQuery(sequence!, DeclaredMembersIterator(vm, query, type, lookupArgs, namedMethods, args.FirstOrDefault() as string),
                    Depth: 1, IteratorType: iterator);
                return true;
            }

            var definition = TypeDeclaration(vm, type);
            if (operation == "GetMembers")
            {
                return AllGuestMembers(vm, query, type, definition, lookupArgs, out result, declaredOnly: true);
            }

            bool handled = LookupDeclaredTypeMember(vm, query, type, definition, lookupArgs, out result);
            if (result is Array { Length: 0 }) result = vm.EmptyArray(lookupType, GenericContext.Empty);
            return handled;
        }

        private static IEnumerable<object?> DeclaredMembersIterator(ManagedVm vm, MethodReference query, TypeReference type,
            object?[] args, bool namedMethods, string? name)
        {
            if (namedMethods && name == null) yield break;
            if (!LookupDeclaredTypeMember(vm, query, type, TypeDeclaration(vm, type), args, out var result) || result is not Array members)
            {
                throw new VmFaultException($"Declared member lookup is unavailable for '{type.FullName}'.");
            }

            foreach (var member in members)
            {
                vm.Tick();
                if (!namedMethods || (member is BclMethod entry ? entry.Metadata.Name : ((MappedMethod)member!).Site.Name) == name)
                {
                    yield return member;
                }
            }
        }

        private static bool LookupDeclaredTypeMember(ManagedVm vm, MethodReference query, TypeReference type, TypeDefinition? definition,
            object?[] args, out object? result)
        {
            if (query.Name is "GetNestedType" or "GetNestedTypes" && type is not FunctionPointerType)
            {
                return TryTypeShape(vm, query, type, definition, args, out result);
            }
            if (type is ArrayType && query.Name is "GetConstructors" or "GetMethod" or "GetMethods")
            {
                return TryMappedMember(vm, query, new BclType(type), args, out result);
            }
            if (definition != null)
            {
                return FindMember(vm, query, type, definition, args, out result);
            }
            if (type is not (GenericParameter or ArrayType or ByReferenceType or PointerType or FunctionPointerType))
            {
                throw new VmFaultException($"Declared member metadata is unavailable for '{type.FullName}'.");
            }

            result = query.ReturnType is ArrayType array ? vm.EmptyArray(array.ElementType, GenericContext.Empty) : null;
            return true;
        }
    }
}
