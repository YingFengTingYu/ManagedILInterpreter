using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryTypeShape(ManagedVm vm, MethodReference site, TypeReference type, TypeDefinition? definition,
            object?[] args, out object? result)
        {
            result = null;
            bool element = type is ArrayType or ByReferenceType or PointerType;
            if (definition == null && site.Name is "get_IsClass" or "get_IsInterface" or "get_IsAbstract" or "get_IsValueType" or "get_IsEnum" &&
                site.HasThis && args.Length == 0 && site.ReturnType.MetadataType == MetadataType.Boolean && ValidScalarSignature(site) &&
                PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) && ManagedVm.ReflectionKind(OpenName(type)) is { } kind)
            {
                result = site.Name switch
                {
                    "get_IsClass" => kind.Class,
                    "get_IsInterface" => kind.Interface,
                    "get_IsAbstract" => kind.Abstract,
                    "get_IsValueType" => kind.Value,
                    _ => kind.Enum
                };
                return true;
            }
            switch (site.Name, args.Length)
            {
                case ("get_TypeInitializer", 0) when site.HasThis && site.FullName == "System.Reflection.ConstructorInfo System.Type::get_TypeInitializer()":
                    var initializer = definition?.Methods.FirstOrDefault(m => m.IsStatic && m.IsConstructor);
                    result = initializer == null ? null : new BclMethod(initializer, type, type);
                    return true;
                case ("get_IsCOMObject", 0) when site.FullName == "System.Boolean System.Type::get_IsCOMObject()" &&
                    site.HasThis && ValidScalarSignature(site):
                    result = PortableHostPlatform.IsWindows() && !type.IsValueType && type is not GenericParameter &&
                        (type is not TypeSpecification || type is GenericInstanceType) &&
                        vm.Ancestors(type, frameworkMetadata: true).Any(entry => !entry.Definition.IsInterface &&
                            (entry.Definition.IsImport || CapabilityType(entry.Type, "System.__ComObject")));
                    return true;
                case ("get_MemberType", 0) when ValidScalarSignature(site) &&
                    CapabilityType(site.ReturnType, "System.Reflection.MemberTypes"):
                    result = (int)(definition?.IsNested == true && type is not GenericParameter ? MemberTypes.NestedType : MemberTypes.TypeInfo);
                    return true;
                case ("get_BaseType", 0) when site.HasThis && ValidScalarSignature(site) &&
                    site.FullName == "System.Type System.Type::get_BaseType()" && type.MetadataType == MetadataType.Object:
                    return true;
                case ("get_BaseType", 0) when site.HasThis && ValidScalarSignature(site) &&
                    site.FullName == "System.Type System.Type::get_BaseType()" && type.FullName == "System.ValueType" && ScalarPlatformType(type):
                    result = new BclType(type.Module.TypeSystem.Object); return true;
                case ("GetInterfaces", 0) when site.HasThis && ValidScalarSignature(site) &&
                    site.FullName == "System.Type[] System.Type::GetInterfaces()":
                    result = TypeArray(vm, site, vm.ReflectedInterfaces(type)); return true;
                case ("get_IsClass" or "get_IsInterface" or "get_IsAbstract", 0) when definition == null &&
                    PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) && ManagedVm.KnownInterfaceName(OpenName(type)):
                    result = site.Name != "get_IsClass"; return true;
                case ("get_IsArray", 0): result = type is ArrayType; return true;
                case ("get_IsSZArray", 0): result = type is ArrayType { IsVector: true }; return true;
                case ("get_IsVariableBoundArray", 0): result = type is ArrayType { IsVector: false }; return true;
                case ("get_IsByRef", 0): result = type is ByReferenceType; return true;
                case ("get_IsPointer", 0): result = type is PointerType; return true;
                case ("get_HasElementType", 0): result = element; return true;
                case ("get_IsNested", 0): result = definition?.IsNested == true; return true;
                case ("get_IsNestedPublic", 0): result = definition?.IsNestedPublic == true; return true;
                case ("get_IsVisible", 0) when site.HasThis && ValidScalarSignature(site) &&
                    site.FullName == "System.Boolean System.Type::get_IsVisible()":
                    result = TypeIsVisible(vm, type); return true;
                case ("get_IsSealed" or "get_IsPublic" or "get_IsNotPublic", 0) when site.HasThis && ValidScalarSignature(site) &&
                    site.DeclaringType.FullName == "System.Type" && site.ReturnType.MetadataType == MetadataType.Boolean &&
                    (definition != null || type is ArrayType or ByReferenceType or PointerType or FunctionPointerType or GenericParameter):
                    // CLR arrays are public and sealed. Other synthesized type shapes have only the public flag.
                    result = site.Name switch
                    {
                        "get_IsSealed" => definition?.IsSealed == true || type is ArrayType,
                        "get_IsPublic" => definition?.IsPublic ?? true,
                        _ => definition?.IsNotPublic == true
                    };
                    return true;
                case ("get_IsNestedPrivate" or "get_IsNestedFamily" or "get_IsNestedAssembly" or "get_IsNestedFamORAssem" or "get_IsNestedFamANDAssem", 0)
                    when definition != null || type.DeclaringType == null:
                    result = site.Name switch
                    {
                        "get_IsNestedPrivate" => definition?.IsNestedPrivate == true,
                        "get_IsNestedFamily" => definition?.IsNestedFamily == true,
                        "get_IsNestedAssembly" => definition?.IsNestedAssembly == true,
                        "get_IsNestedFamORAssem" => definition?.IsNestedFamilyOrAssembly == true,
                        _ => definition?.IsNestedFamilyAndAssembly == true
                    };
                    return true;
                case ("get_DeclaringType" or "get_ReflectedType", 0):
                    var declaring = type is GenericParameter p ? p.Owner switch
                    {
                        MethodReference m => m.DeclaringType,
                        TypeReference t => t,
                        _ => null
                    } : definition?.DeclaringType ?? type.DeclaringType;
                    result = declaring == null ? null : new BclType(declaring); return true;
                case ("GetElementType", 0):
                    result = element ? new BclType(((TypeSpecification)type).ElementType) : null;
                    return true;
                case ("GetArrayRank", 0): result = (type as ArrayType ?? throw new ArgumentException("Expected an array type.")).Rank; return true;
                case ("get_Name", 0) when element:
                    result = ShapeName(type);
                    return true;
                case ("MakeByRefType" or "MakePointerType", 0):
                    if (type is ByReferenceType)
                    {
                        throw new TypeLoadException($"Cannot use '{type}' as an element type.");
                    }

                    result = new BclType(site.Name == "MakeByRefType" ? new ByReferenceType(type) : new PointerType(type));
                    return true;
                case ("MakeArrayType", 0 or 1):
                    int rank = args.Length == 0 ? 1 : (int)args[0]!;
                    if (rank <= 0)
                    {
                        throw new IndexOutOfRangeException();
                    }

                    if (rank > 32 || type is ByReferenceType || type.MetadataType is MetadataType.Void or MetadataType.TypedByReference ||
                                            OpenName(type) is "System.Span`1" or "System.ReadOnlySpan`1" ||
                                            definition?.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute") == true)
                    {
                        throw new TypeLoadException($"Invalid array of '{type}' with rank {rank}.");
                    }

                    var array = new ArrayType(type, rank);
                    if (args.Length == 1 && rank == 1)
                    {
                        array.Dimensions[0] = new ArrayDimension(0, null);
                    }

                    result = new BclType(array); return true;
                case ("GetNestedType", 1 or 2):
                case ("GetNestedTypes", 0 or 1):
                    bool single = site.Name == "GetNestedType";
                    string? name = single ? (string?)args[0] ?? throw new ArgumentNullException("name") : null;
                    var flags = args.Length > (single ? 1 : 0) ? (BindingFlags)(int)args[^1]! : BindingFlags.Public;
                    if (definition == null && !(element || type.IsPrimitive || type is GenericParameter || type.MetadataType == MetadataType.Void))
                    {
                        throw new VmFaultException($"Nested type metadata is unavailable for '{type.FullName}'.");
                    }

                    var nested = new List<TypeReference>();
                    if (definition != null && (name == null || (name = NestedLookupName(definition, name)) != null))
                    {
                        var comparison = flags.HasFlag(BindingFlags.IgnoreCase) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        foreach (var child in definition.NestedTypes)
                        {
                            vm.Tick();
                            if (flags.HasFlag(child.IsNestedPublic ? BindingFlags.Public : BindingFlags.NonPublic) &&
                                (name == null || string.Equals(child.Name, name, comparison)))
                            {
                                nested.Add(child);
                            }
                        }
                    }
                    if (single && nested.Count > 1)
                    {
                        throw new AmbiguousMatchException();
                    }

                    result = single ? (nested.Count == 0 ? null : new BclType(nested[0])) : TypeArray(vm, site, nested);
                    return true;
                default: return false;
            }
        }

        private static bool TypeIsVisible(ManagedVm vm, TypeReference type, int depth = 0)
        {
            const int maximumTypeNesting = 96;
            if (depth == maximumTypeNesting)
            {
                throw new VmLimitException("Reflected visibility type nesting exceeds the mod limit.");
            }

            if (type is GenericParameter or FunctionPointerType)
            {
                return true;
            }
            if (type is GenericInstanceType generic)
            {
                return TypeIsVisible(vm, generic.ElementType, depth + 1) &&
                    generic.GenericArguments.All(argument => TypeIsVisible(vm, argument, depth + 1));
            }
            if (type is TypeSpecification element)
            {
                return TypeIsVisible(vm, element.ElementType, depth + 1);
            }

            vm.Tick();
            var definition = vm.FindGuestType(type) ?? FrameworkTypeDefinition(type) ??
                throw new VmFaultException($"Visibility metadata is unavailable for '{type.FullName}'.");
            return Visible(definition);
        }

        private static string? NestedLookupName(TypeDefinition definition, string name)
        {
            int dot = name.LastIndexOf('.');
            if (dot < 0) return name;
            while (definition.DeclaringType is { } enclosing) definition = enclosing;
            return dot > 0 && name.AsSpan(0, dot).SequenceEqual(definition.Namespace) ? name[(dot + 1)..] : null;
        }

        private static string ShapeName(TypeReference type) => type switch
        {
            FunctionPointerType => string.Empty,
            ArrayType array => ShapeName(array.ElementType) + (array.IsVector ? "[]" : array.Rank == 1 ? "[*]" :
                "[" + new string(',', array.Rank - 1) + "]"),
            ByReferenceType address => ShapeName(address.ElementType) + "&",
            PointerType pointer => ShapeName(pointer.ElementType) + "*",
            _ => type.Name
        };

        private static bool TryDirectField(ManagedVm vm, MethodReference site, BclField field, GenericContext scope,
            object?[] args, out object? result)
        {
            result = null;
            if (site.Name is not ("GetValueDirect" or "SetValueDirect"))
            {
                return false;
            }

            if (args[0] is not VmTypedReference typed)
            {
                throw new ArgumentException("Expected an initialized TypedReference.");
            }

            var instance = typed.Address.Value;
            if (site.Name == "GetValueDirect")
            {
                result = ReadReflectedField(vm, field, scope, instance);
                return true;
            }
            CheckFieldTarget(vm, field, instance);
            var member = new FieldReference(field.Metadata.Name, field.Metadata.FieldType, field.DeclaringType);
            var type = vm.ResolveType(field.Metadata.FieldType, scope);
            if (field.Metadata.IsLiteral || field.Metadata.IsStatic && field.Metadata.IsInitOnly)
            {
                throw new FieldAccessException($"Cannot assign to '{member.FullName}'.");
            }

            object? value = args[1];
            if (value is not null && !vm.IsInstance(value, type, GenericContext.Empty))
            {
                throw new ArgumentException($"Value does not match '{type.FullName}'.");
            }

            vm.WriteField(member, scope, instance, value ?? vm.Default(type, GenericContext.Empty));
            if (!field.Metadata.IsStatic && typed.Element.IsValueType)
            {
                typed.Address.Value = instance;
            }

            return true;
        }
    }
}
