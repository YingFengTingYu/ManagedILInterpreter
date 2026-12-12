#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Half = ManagedILInterpreter.PortableHalf;
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

using System.Reflection;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static TypeCode GetMetadataTypeCode(ManagedVm vm, TypeReference? type)
        {
            if (type is null) return TypeCode.Empty;
            if (type is TypeSpecification and not GenericInstanceType or GenericParameter) return TypeCode.Object;
            if ((vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is { IsEnum: true } enumeration)
                type = enumeration.Fields.Single(field => field.Name == "value__").FieldType;
            if (!PackageAssemblies.IsFramework(PackageAssemblies.Scope(type))) return TypeCode.Object;
            return type.FullName switch
            {
                "System.DBNull" => TypeCode.DBNull,
                "System.Boolean" => TypeCode.Boolean,
                "System.Char" => TypeCode.Char,
                "System.SByte" => TypeCode.SByte,
                "System.Byte" => TypeCode.Byte,
                "System.Int16" => TypeCode.Int16,
                "System.UInt16" => TypeCode.UInt16,
                "System.Int32" => TypeCode.Int32,
                "System.UInt32" => TypeCode.UInt32,
                "System.Int64" => TypeCode.Int64,
                "System.UInt64" => TypeCode.UInt64,
                "System.Single" => TypeCode.Single,
                "System.Double" => TypeCode.Double,
                "System.Decimal" => TypeCode.Decimal,
                "System.DateTime" => TypeCode.DateTime,
                "System.String" => TypeCode.String,
                _ => TypeCode.Object
            };
        }

        // Guest metadata descriptors never contain a host System.Type, MethodInfo or FieldInfo.
        internal static TypeReference? RuntimeTypeOf(ManagedVm vm, ModuleDefinition module, object? target)
        {
            var standard = module.TypeSystem;
            return target switch
            {
                object builder when EmitBuilderType(builder) is { } builderType => builderType,
                GuestObject g => g.Type,
                GuestEnum e => e.Type,
                GuestRectangularArray array => array.Type,
                Array vector when vm.ArrayElementType(vector) is { } element => new ArrayType(element),
                BclType { Signature: not null } modified =>
                    new TypeReference("System.Reflection", ModifiedTypeName(modified.Metadata), module, standard.CoreLibrary),
                BclType => new TypeReference("System", "RuntimeType", module, standard.CoreLibrary),
                DefaultReflectionBinder => DefaultBinderType(module),
                DefaultBinderState => new TypeReference("", "BinderState", module, standard.CoreLibrary)
                {
                    DeclaringType = DefaultBinderType(module)
                },
                LinqQuery { IteratorType: { } iterator } => iterator,
                IFrameworkValue f => f.Type,
                object value when ReferenceEquals(value, EmptyFieldBindingValue) => new TypeReference("System", "Empty", module, standard.CoreLibrary),
                object value when value.GetType() == typeof(object) => standard.Object,
                System.Net.Sockets.SocketException => Catalog.Value.FindExported("System.Net.Primitives", SocketExceptionName),
                System.Text.Json.JsonException => Catalog.Value.FindExported(JsonNamespace, JsonExceptionName),
                System.Threading.Channels.ChannelClosedException => Catalog.Value.FindExported("System.Threading.Channels", "System.Threading.Channels.ChannelClosedException"),
                Exception ex when ex.GetType().Assembly == typeof(Exception).Assembly =>
                    new TypeReference(ex.GetType().Namespace, ex.GetType().Name, module, standard.CoreLibrary),
                bool => standard.Boolean,
                string => standard.String,
                char => standard.Char,
                int => standard.Int32,
                uint => standard.UInt32,
                long => standard.Int64,
                ulong => standard.UInt64,
                nint => standard.IntPtr,
                nuint => standard.UIntPtr,
                byte => standard.Byte,
                sbyte => standard.SByte,
                short => standard.Int16,
                ushort => standard.UInt16,
                double => standard.Double,
                float => standard.Single,
                Half => new TypeReference("System", "Half", module, standard.CoreLibrary, true),
                Int128 => new TypeReference("System", "Int128", module, standard.CoreLibrary, true),
                UInt128 => new TypeReference("System", "UInt128", module, standard.CoreLibrary, true),
                System.Numerics.BigInteger => BigIntegerType,
                Guid => new TypeReference("System", "Guid", module, standard.CoreLibrary, true),
                Version => new TypeReference("System", "Version", module, standard.CoreLibrary),
                decimal => new TypeReference("System", "Decimal", module, standard.CoreLibrary, true),
                TimeSpan => new TypeReference("System", "TimeSpan", module, standard.CoreLibrary, true),
                DateTime => new TypeReference("System", "DateTime", module, standard.CoreLibrary, true),
                DateTimeOffset => new TypeReference("System", "DateTimeOffset", module, standard.CoreLibrary, true),
                System.Runtime.InteropServices.OSPlatform => new TypeReference("System.Runtime.InteropServices", "OSPlatform", module, standard.CoreLibrary, true),
                Index => new TypeReference("System", "Index", module, standard.CoreLibrary, true),
                System.Collections.DictionaryEntry => new TypeReference("System.Collections", "DictionaryEntry", module, standard.CoreLibrary, true),
                System.Range => new TypeReference("System", "Range", module, standard.CoreLibrary, true),
                ParameterModifier => new TypeReference("System.Reflection", "ParameterModifier", module, standard.CoreLibrary, true),
                Rune => new TypeReference("System.Text", "Rune", module, standard.CoreLibrary, true),
                CancellationToken or GuestCancellationToken => new TypeReference("System.Threading", "CancellationToken", module, standard.CoreLibrary, true),
                GuestCancellationRegistration => new TypeReference("System.Threading", "CancellationTokenRegistration", module, standard.CoreLibrary, true),
                GuestDomainSetup => new TypeReference("System", "AppDomainSetup", module, standard.CoreLibrary),
                null => throw new NullReferenceException(),
                _ => null
            };
        }

        internal sealed record BclType(TypeReference Metadata)
        {
            internal TypeReference? EmitType { get; init; }
            internal BclType? EmitGenericDefinition { get; init; }
            internal BclType? EmitElementType { get; init; }
            internal ModifiedSignature? Signature { get; init; }
            public bool Equals(BclType? other) => ReferenceEquals(this, other) ||
                Signature == null && other is { Signature: null } && ReflectionKey(Metadata) == ReflectionKey(other.Metadata);
            public override int GetHashCode() => Signature == null ? StringComparer.Ordinal.GetHashCode(ReflectionKey(Metadata)) :
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        }

        // Runtime Type objects have reference identity within the receiving guest session.
        private static BclType InternType(ManagedVm vm, BclType type)
        {
            if (type.Signature != null || type.EmitType != null) return type;
            string key = ReflectionKey(type.Metadata);
            if (vm.ReflectedTypes.TryGetValue(key, out var existing) && existing.TryGetTarget(out var descriptor))
            {
                return descriptor;
            }
            vm.CheckMaterializedLayout(type.Metadata);

            if (existing == null) CheckLength(vm.ReflectedTypes.Count + 1);
            vm.RootReflectedType(key, type);
            vm.ReflectedTypes[key] = new(type);
            return type;
        }
        private sealed record BclField(FieldDefinition Metadata, TypeReference DeclaringType, TypeReference ReflectedType)
        {
            internal TypeReference? EmitType { get; init; }
            internal BclType? EmitDeclaringType { get; init; }
        }
        private sealed record BclMethod(MethodDefinition Metadata, TypeReference DeclaringType, TypeReference ReflectedType,
            TypeReference[]? MethodArguments = null)
        {
            internal TypeReference? EmitType { get; init; }
            internal BclMethod? EmitGenericDefinition { get; init; }
            internal BclType? EmitDeclaringType { get; init; }

            public bool Equals(BclMethod? other) => other is not null && Metadata == other.Metadata
                && ReflectionKey(ReflectedType) == ReflectionKey(other.ReflectedType)
                && (MethodArguments is null ? other.MethodArguments is null : other.MethodArguments is { } arguments
                    && MethodArguments.Select(ReflectionKey).SequenceEqual(arguments.Select(ReflectionKey)));
            public override int GetHashCode() => HashCode.Combine(Metadata, ReflectionKey(ReflectedType));
        }
        private sealed record BclProperty(PropertyDefinition Metadata, TypeReference DeclaringType, TypeReference ReflectedType)
        {
            internal TypeReference? EmitType { get; init; }
            internal TypeReference[]? EmitIndexTypes { get; init; }

            public MethodDefinition? Getter => VisibleAccessor(Metadata.GetMethod);
            public MethodDefinition? Setter => VisibleAccessor(Metadata.SetMethod);

            public MethodDefinition? VisibleAccessor(MethodDefinition? method) =>
                method?.IsPrivate == true && !Matches(DeclaringType, ReflectedType) ? null : method;
        }

        private static bool TryReflection(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = OpenName(method.DeclaringType);
            var name = method.Name;
            if (method.FullName == "System.Boolean System.Reflection.MemberInfo::get_IsCollectible()" &&
                method.HasThis && ValidScalarSignature(method) && TryMemberCollectibility(vm, target, out var collectible))
            {
                result = collectible;
                return true;
            }
            if (name == "ToString" && method.HasThis && args.Length == 0 && method.ReturnType.MetadataType == MetadataType.String &&
                owner is "System.Object" or "System.Reflection.MemberInfo" or "System.Reflection.MethodBase" or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo" &&
                target is BclMethod entry)
            {
                var generic = GenericContext.For(entry.DeclaringType) with { Methods = entry.MethodArguments ?? [] };
                var definition = entry.Metadata;
                var parameters = definition.Parameters.Select(p => SignatureTypeName(vm.ResolveType(p.ParameterType, generic)));
                string arguments = definition.HasGenericParameters ? "[" + string.Join(",", (entry.MethodArguments ??
                    definition.GenericParameters.Cast<TypeReference>().ToArray()).Select(ReflectionDisplayName)) + "]" : "";
                result = SignatureTypeName(vm.ResolveType(definition.ReturnType, generic)) + " " + definition.Name +
                    arguments + "(" + string.Join(", ", parameters) + ")";
                return true;
            }
            if (target is BclType display && owner == "System.Object" && name == "ToString" && args.Length == 0)
            {
                result = ReflectionDisplayName(display.Metadata);
                return true;
            }
            if (TryDomainApi(vm, method, target, args, out result) || TryModuleApi(vm, method, target, args, out result))
            {
                return true;
            }

            if (TryTypeInfo(vm, method, target, args, out result) || TryMetadataDefinition(vm, method, target, args, out result) ||
                TryMonoHandle(vm, method, target, args, out result) ||
                TryParameters(vm, method, target, args, out result) || TryGuestAttributes(vm, method, target, args, out result)
                            || TryMappedMember(vm, method, target, args, out result))
            {
                return true;
            }
            if (target is Exception error && owner == "System.Exception" && name == "get_InnerException")
            {
                result = error.InnerException is GuestException guest ? guest.Value : error.InnerException;
                return true;
            }
            if (TryActivateGuest(vm, method, args, out result))
            {
                return true;
            }
            if (!method.HasThis && ValidScalarSignature(method) && args.Length == 1 &&
                method.FullName == "System.Reflection.MethodInfo System.Reflection.RuntimeReflectionExtensions::GetRuntimeBaseDefinition(System.Reflection.MethodInfo)")
            {
                PortableHostGuards.ThrowIfNull(args[0], "method");
                var site = new MethodReference("GetBaseDefinition", method.ReturnType, method.ReturnType) { HasThis = true };
                result = vm.Call(site, GenericContext.Empty, args[0], [], true);
                return true;
            }
            if (method.FullName == "System.TypeCode System.Type::GetTypeCode(System.Type)" &&
                !method.HasThis && args is [null or BclType])
            {
                result = (int)GetMetadataTypeCode(vm, (args[0] as BclType)?.Metadata);
                return true;
            }
            if (method.FullName == "System.Boolean System.Type::IsEquivalentTo(System.Type)" &&
                method.HasThis && target is BclType leftType && args is [null or BclType])
            {
                var rightType = args[0] as BclType;
                if (rightType == null || leftType.Equals(rightType))
                {
                    result = rightType != null;
                    return true;
                }
                if (!MayHaveInteropIdentity(leftType.Metadata) || !MayHaveInteropIdentity(rightType.Metadata))
                {
                    result = false;
                    return true;
                }

                bool MayHaveInteropIdentity(TypeReference candidate)
                {
                    if (candidate is TypeSpecification specification)
                        return candidate is not GenericInstanceType && MayHaveInteropIdentity(specification.ElementType);
                    var definition = vm.FindGuestType(candidate) ?? FrameworkTypeDefinition(candidate);
                    return definition != null && (definition.IsImport || definition.CustomAttributes.Any(attribute =>
                        attribute.AttributeType.FullName == "System.Runtime.InteropServices.TypeIdentifierAttribute") ||
                        definition.Module.Assembly.CustomAttributes.Any(attribute =>
                            attribute.AttributeType.FullName is "System.Runtime.InteropServices.ImportedFromTypeLibAttribute" or
                                "System.Runtime.InteropServices.PrimaryInteropAssemblyAttribute"));
                }
            }
            if (owner == "System.Nullable" && name == "GetUnderlyingType" && args.Length == 1)
            {
                if (args[0] is null)
                {
                    throw new ArgumentNullException("nullableType");
                }

                if (args[0] is not BclType type)
                {
                    return false;
                }

                result = ManagedVm.NullableElement(type.Metadata) is { } element ? new BclType(element) : null;
                return true;
            }
            if (owner == "System.Type" && name == "GetTypeFromHandle" && args is [VmTypeHandle token])
            {
                result = token.Type == null ? null : new BclType(ReflectedTokenType(vm, token.Type)); return true;
            }
            if (TryTypedReference(vm, method, owner, name, target, args, out result))
            {
                return true;
            }

            if (IsTypeDescriptorGetType(method) || owner is "System.Object" or "System.Exception" && name == "GetType" && method.HasThis &&
                args.Length == 0 && method.ReturnType.FullName == "System.Type")
            {
                var type = RuntimeTypeOf(vm, method.Module, target);
                if (type is null)
                {
                    return false;
                }

                result = new BclType(type); return true;
            }
            if (name is "op_Equality" or "op_Inequality" && args.Length == 2 &&
                owner is "System.Type" or "System.Reflection.MemberInfo" or "System.Reflection.MethodBase" or
                    "System.Reflection.FieldInfo" or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo" or
                    "System.Reflection.EventInfo" or "System.Reflection.PropertyInfo")
            {
                bool equal = (args[0], args[1]) switch
                {
                    (BclType { Signature: not null } a, BclType { Signature: not null } b) when !ReferenceEquals(a, b) =>
                        throw new NotSupportedException("Modified types do not support equality."),
                    (BclType a, BclType b) => a.Equals(b),
                    (BclMethod a, BclMethod b) => a.Equals(b),
                    (MappedMethod a, MappedMethod b) => a.Equals(b),
                    (BoundProperty a, BoundProperty b) => a.Equals(b),
                    (StringOperator a, StringOperator b) => a.Inequality == b.Inequality,
                    (BclProperty a, BclProperty b) => a.Metadata == b.Metadata && Matches(a.ReflectedType, b.ReflectedType),
                    (BclField a, BclField b) => a.Metadata == b.Metadata && Matches(a.ReflectedType, b.ReflectedType),
                    (GuestEvent a, GuestEvent b) => a.Definition == b.Definition && Matches(a.Reflected, b.Reflected),
                    _ => ReferenceEquals(args[0], args[1])
                };
                result = name == "op_Equality" ? equal : !equal; return true;
            }
            if (owner is "System.Type" or "System.Reflection.MemberInfo" && target is BclType descriptor)
            {
                if (TryInterfaceMap(vm, method, descriptor, args, out result))
                {
                    return true;
                }

                var type = descriptor.Metadata;
                var guestDefinition = vm.FindGuestType(type);
                var definition = guestDefinition ?? FrameworkTypeDefinition(type);
                if (method.FullName == "System.Guid System.Type::get_GUID()" && method.HasThis && ValidScalarSignature(method) &&
                    TryTypeGuid(vm, type, definition, out var guid))
                {
                    result = guid;
                    return true;
                }
                if (TryInvokeNamedMember(vm, method, type, guestDefinition, args, out result))
                {
                    return true;
                }
                if (TryNamedMembers(vm, method, type, definition, args, out result))
                {
                    return true;
                }
                if (TryTypeShape(vm, method, type, definition, args, out result))
                {
                    if (descriptor.EmitType != null && result is BclType shaped)
                    {
                        if (name is "MakeArrayType" or "MakeByRefType" or "MakePointerType")
                            result = shaped with { EmitType = EmitProjectionType(method.Module, "SymbolType"), EmitElementType = descriptor };
                        else if (name == "GetElementType" && descriptor.EmitElementType != null)
                            result = descriptor.EmitElementType;
                    }
                    return true;
                }

                switch (name)
                {
                    case "get_BaseType" when descriptor.EmitType?.Name == "GenericTypeParameterBuilder" && type is GenericParameter parameterBuilder:
                        result = EmitParameterBaseType(parameterBuilder); return true;
                    case "get_BaseType" when definition != null:
                        result = definition.BaseType == null ? null : new BclType(vm.ResolveType(definition.BaseType, GenericContext.For(type)));
                        return true;
                    case "ToString": result = ReflectionDisplayName(type); return true;
                    case "get_Name": result = type.Name; return true;
                    case "get_FullName": result = QualifiedTypeName(vm, type, includeAssembly: false); return true;
                    case "get_Namespace":
                        type = type.GetElementType();
                        if (type is GenericParameter parameterNamespace)
                        {
                            type = parameterNamespace.Owner switch
                            {
                                MethodReference declaringMethod => declaringMethod.DeclaringType,
                                TypeReference declaringType => declaringType,
                                _ => type
                            };
                        }
                        while (type.DeclaringType is { } enclosing)
                        {
                            type = enclosing;
                        }

                        result = string.IsNullOrEmpty(type.Namespace) ? null : type.Namespace; return true;
                    case "get_IsValueType": result = type.IsValueType; return true;
                    case "get_IsByRefLike" when method.FullName == "System.Boolean System.Type::get_IsByRefLike()" &&
                        method.HasThis && args.Length == 0:
                        result = IsByRefLike(vm, type); return true;
                    case "get_IsClass" or "get_IsInterface" or "get_IsAbstract" when PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) &&
                        OpenName(type) is "System.IDisposable" or "System.IComparable" or "System.IComparable`1" or "System.IEquatable`1"
                        or "System.Collections.IEnumerable" or "System.Collections.IEnumerator" or "System.Collections.ICollection" or "System.Collections.IList"
                        or "System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.IEnumerator`1" or "System.Collections.Generic.IList`1"
                        or "System.Collections.Generic.ICollection`1" or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.IReadOnlyCollection`1":
                        result = name != "get_IsClass"; return true;
                    case "get_IsClass" when definition != null:
                        result = !definition.IsInterface && !definition.IsValueType; return true;
                    case "get_IsClass" when type is GenericParameter parameter:
                        result = !parameter.HasNotNullableValueTypeConstraint; return true;
                    case "get_IsClass" when type is ArrayType or ByReferenceType or PointerType or FunctionPointerType ||
                        type.MetadataType is MetadataType.Object or MetadataType.String:
                        result = true; return true;
                    case "get_IsClass" when type.IsValueType || type.MetadataType == MetadataType.Void:
                        result = false; return true;
                    case "get_IsClass" when PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) &&
                        NamedPlatformType(type.Module, OpenName(type), false) is { } knownPlatformType:
                        result = !knownPlatformType.IsValueType; return true;
                    case "get_IsInterface" when definition != null: result = definition.IsInterface; return true;
                    case "get_IsAbstract" when definition != null: result = definition.IsAbstract; return true;
                    case "get_IsImport" when method.FullName == "System.Boolean System.Type::get_IsImport()" && method.HasThis &&
                        ValidScalarSignature(method) && (definition != null || type is TypeSpecification and not GenericInstanceType or GenericParameter):
                        result = definition?.IsImport == true; return true;
                    case "get_IsAbstract" or "get_IsInterface" when type is TypeSpecification and not GenericInstanceType or GenericParameter ||
                        type.IsValueType || type.MetadataType is MetadataType.Object or MetadataType.String:
                        result = false; return true;
                    case "get_IsClass" or "get_IsInterface" or "get_IsAbstract" or "get_BaseType":
                        throw new VmFaultException($"Missing type classification for '{type.FullName}' ({PackageAssemblies.Scope(type).Name}) in {name}.");
                    case "get_IsPrimitive": result = type.IsPrimitive && ScalarPlatformType(type); return true;
                    case "get_IsEnum" when definition is not null: result = definition.IsEnum; return true;
                    case "get_IsEnum" when IsBoundEnumType(type): result = true; return true;
                    case "get_IsEnum" when type is TypeSpecification or GenericParameter || type.IsPrimitive ||
                            ScalarPlatformType(type) && NamedPlatformType(type.Module, type.FullName, false) != null:
                        result = false; return true;
                    case "IsSubclassOf" when args is [BclType requested]:
                        result = vm.IsStrictSubclass(type, requested.Metadata); return true;
                    case "IsSubclassOf" when args is [null]: throw new ArgumentNullException("type");
                    case "IsAssignableFrom" when args is [BclType actual]: result = vm.IsGuestAssignable(actual.Metadata, type, frameworkMetadata: true); return true;
                    case "IsAssignableTo" when args is [BclType requestedType]: result = vm.IsGuestAssignable(type, requestedType.Metadata, frameworkMetadata: true); return true;
                    case "IsAssignableFrom" or "IsAssignableTo" when args is [null]: result = false; return true;
                    case "get_StructLayoutAttribute" when definition != null || type is TypeSpecification or GenericParameter:
                        result = GuestLayout(vm, definition); return true;
                    case "IsInstanceOfType" when args.Length == 1:
                        result = vm.IsInstance(args[0], type, GenericContext.Empty); return true;
                }
                if (ReflectGenericType(vm, method, descriptor, definition, args, out result))
                {
                    return true;
                }
                if (definition is null)
                {
                    if (name is "GetMembers" or "GetMethods")
                    {
                        throw new VmFaultException($"{name} is unavailable for framework type '{type.FullName}'.");
                    }

                    return false;
                }
                if (name is "GetMethod" or "GetMethods" or "GetConstructor" or "GetConstructors" or
                    "GetField" or "GetFields" or "GetProperty" or "GetProperties" or "GetEvent" or "GetEvents")
                {
                    return FindMember(vm, method, type, definition, args, out result);
                }
                if (name == "GetMembers" && method.HasThis && ValidScalarSignature(method) && method.FullName is
                    "System.Reflection.MemberInfo[] System.Type::GetMembers()" or
                    "System.Reflection.MemberInfo[] System.Type::GetMembers(System.Reflection.BindingFlags)")
                {
                    return AllGuestMembers(vm, method, type, definition, args, out result);
                }
            }
            if (target is BclField field && owner is "System.Reflection.MemberInfo" or "System.Reflection.FieldInfo")
            {
                var scope = GenericContext.For(field.DeclaringType);
                if (TryDirectField(vm, method, field, scope, args, out result))
                {
                    return true;
                }

                switch (name)
                {
                    case "get_Name": result = field.Metadata.Name; return true;
                    case "get_DeclaringType" or "get_ReflectedType":
                        result = field.EmitDeclaringType ?? ReflectedMemberOwner(vm, field.Metadata.DeclaringType,
                            name == "get_DeclaringType" ? field.DeclaringType : field.ReflectedType);
                        return true;
                    case "get_FieldType": result = new BclType(vm.ResolveType(field.Metadata.FieldType, scope)); return true;
                    case "get_Attributes": result = (int)field.Metadata.Attributes; return true;
                    case "get_MemberType": result = (int)MemberTypes.Field; return true;
                    case "get_IsLiteral": result = field.Metadata.IsLiteral; return true;
                    case "get_IsInitOnly": result = field.Metadata.IsInitOnly; return true;
                    case "get_IsStatic": result = field.Metadata.IsStatic; return true;
                    case "get_IsPublic": result = field.Metadata.IsPublic; return true;
                    case "get_IsPrivate": result = field.Metadata.IsPrivate; return true;
                    case "get_IsAssembly": result = field.Metadata.IsAssembly; return true;
                    case "get_IsFamily": result = field.Metadata.IsFamily; return true;
                    case "get_IsFamilyOrAssembly": result = field.Metadata.IsFamilyOrAssembly; return true;
                    case "get_IsFamilyAndAssembly": result = field.Metadata.IsFamilyAndAssembly; return true;
                    case "get_IsSpecialName": result = field.Metadata.IsSpecialName; return true;
                    case "get_IsNotSerialized": result = field.Metadata.IsNotSerialized; return true;
                    case "GetRawConstantValue":
                        if (!field.Metadata.HasConstant)
                        {
                            throw new InvalidOperationException("The field has no metadata constant.");
                        }

                        result = field.Metadata.Constant; return true;
                    case "GetValue" when args.Length == 1:
                        result = ReadReflectedField(vm, field, scope, args[0]);
                        return true;
                    case "SetValue" when args is [_, _] or [_, _, int, _, null or System.Globalization.CultureInfo]:
                        WriteReflectedField(vm, field, scope, args[0], args[1], InvocationOptions(args, 2));
                        return true;
                }
            }
            if (target is BclMethod function && owner is "System.Reflection.MemberInfo" or "System.Reflection.MethodInfo"
                or "System.Reflection.MethodBase" or "System.Reflection.ConstructorInfo")
            {
                if (name == "Invoke" && (function.EmitDeclaringType != null || function.EmitGenericDefinition != null))
                    throw new NotSupportedException("A projected member can be used as an IL operand before runtime reflection is available.");
                var scope = GenericContext.For(function.DeclaringType) with { Methods = function.MethodArguments ?? [] };
                if (ReflectGenericMethod(vm, method, function, args, out result))
                {
                    return true;
                }
                switch (name)
                {
                    case "Equals" when args.Length == 1 && method.Parameters[0].ParameterType.MetadataType == MetadataType.Object:
                        result = args[0] is BclMethod other && function.Equals(other); return true;
                    case "GetHashCode" when args.Length == 0:
                        result = function.GetHashCode(); return true;
                    case "get_Name": result = function.Metadata.Name; return true;
                    case "get_DeclaringType" or "get_ReflectedType":
                        result = function.EmitDeclaringType ?? ReflectedMemberOwner(vm, function.Metadata.DeclaringType,
                            name == "get_DeclaringType" ? function.DeclaringType : function.ReflectedType);
                        return true;
                    case "get_IsStatic": result = function.Metadata.IsStatic; return true;
                    case "get_IsPublic": result = function.Metadata.IsPublic; return true;
                    case "get_IsPrivate": result = function.Metadata.IsPrivate; return true;
                    case "get_IsAssembly": result = function.Metadata.IsAssembly; return true;
                    case "get_IsFamily": result = function.Metadata.IsFamily; return true;
                    case "get_IsFamilyOrAssembly": result = function.Metadata.IsFamilyOrAssembly; return true;
                    case "get_IsFamilyAndAssembly": result = function.Metadata.IsFamilyAndAssembly; return true;
                    case "get_IsFinal": result = function.Metadata.IsFinal; return true;
                    case "get_IsHideBySig": result = function.Metadata.IsHideBySig; return true;
                    case "get_IsSpecialName": result = function.Metadata.IsSpecialName; return true;
                    case "get_IsConstructor": result = function.Metadata.IsConstructor && !function.Metadata.IsStatic; return true;
                    case "get_MemberType":
                        result = (int)(function.Metadata.IsConstructor ? MemberTypes.Constructor : MemberTypes.Method); return true;
                    case "get_IsAbstract": result = function.Metadata.IsAbstract; return true;
                    case "get_IsVirtual": result = function.Metadata.IsVirtual; return true;
                    case "get_Attributes": result = (int)function.Metadata.Attributes; return true;
                    case "get_CallingConvention":
                        const int conventionMask = 0x0f;
                        var convention = ((int)function.Metadata.CallingConvention & conventionMask) == (int)MethodCallingConvention.VarArg
                            ? CallingConventions.VarArgs : CallingConventions.Standard;
                        if (function.Metadata.HasThis) { convention |= CallingConventions.HasThis; }
                        if (function.Metadata.ExplicitThis) { convention |= CallingConventions.ExplicitThis; }
                        result = (int)convention; return true;
                    case "get_MethodImplementationFlags" or "GetMethodImplementationFlags": result = (int)function.Metadata.ImplAttributes; return true;
                    case "GetMethodBody":
                        if (function.EmitType != null) throw new InvalidOperationException();
                        result = !IsFrameworkMetadata(function.Metadata.DeclaringType) && function.Metadata.HasBody ? new GuestBody(function) : null;
                        return true;
                    case "GetBaseDefinition":
                        var baseMethod = function;
                        for (int depth = 0; ParentMethod(vm, baseMethod) is { } parent; depth++)
                        {
                            if (depth >= 256)
                            {
                                throw new VmFaultException("Invalid guest method ancestry.");
                            }

                            baseMethod = parent;
                        }
                        result = baseMethod; return true;
                    case "get_ReturnType": result = new BclType(vm.ResolveType(function.Metadata.ReturnType, scope)); return true;
                    case "Invoke" when function.Metadata.IsConstructor &&
                        args is [null or object[]] or [int, _, null or object[], null or System.Globalization.CultureInfo]:
                        var values = (object?[]?)args[args.Length == 1 ? 0 : 2] ?? [];
                        result = ConstructReflected(vm, function, values, args.Length == 1 ? default : InvocationOptions(args, 0));
                        return true;
                    case "Invoke" when args is [_, null or object[]] or [_, int, _, null or object[], null or System.Globalization.CultureInfo]:
                        var input = (object?[]?)args[args.Length == 2 ? 1 : 3] ?? [];
                        result = InvokeMember(vm, function.Metadata, function.DeclaringType, args[0], input, function.MethodArguments,
                            args.Length == 2 ? default : InvocationOptions(args, 1));
                        return true;
                }
            }
            if (target is BclProperty property && owner is "System.Reflection.PropertyInfo" or "System.Reflection.MemberInfo")
            {
                return PropertyOperation(vm, method, property, args, out result);
            }
            return false;
        }

        private static void CheckFieldTarget(ManagedVm vm, BclField field, object? receiver)
        {
            if (field.EmitDeclaringType != null)
                throw new NotSupportedException("A projected field can be used as an IL operand before runtime reflection is available.");
            if (IsOpen(vm, field.DeclaringType))
            {
                throw new InvalidOperationException("Cannot access a field on a type with unbound generic parameters.");
            }
            if (!field.Metadata.IsStatic && !vm.IsInstance(receiver, field.DeclaringType, GenericContext.Empty))
            {
                if (receiver == null)
                {
                    throw new TargetException("An instance field requires a target.");
                }
                throw new ArgumentException("Object does not match the declaring field type.");
            }
        }

        private static void WriteReflectedField(ManagedVm vm, BclField field, GenericContext scope,
            object? receiver, object? supplied, ReflectedInvocation invocation = default)
        {
            CheckFieldTarget(vm, field, receiver);
            var metadata = field.Metadata;
            if (metadata.IsLiteral || metadata.IsStatic && metadata.IsInitOnly)
            {
                throw new FieldAccessException($"Cannot assign to '{metadata.FullName}'.");
            }

            var destination = vm.ResolveType(metadata.FieldType, scope);
            var value = ConvertReflectedValue(vm, supplied, destination, invocation, out _);
            var writable = new FieldReference(metadata.Name, metadata.FieldType, field.DeclaringType);
            vm.WriteField(writable, scope, receiver, value);
        }

        private static object? ReadReflectedField(ManagedVm vm, BclField field, GenericContext scope, object? receiver)
        {
            CheckFieldTarget(vm, field, receiver);
            var metadata = field.Metadata;
            var type = vm.ResolveType(metadata.FieldType, scope);
            if (metadata.IsLiteral && metadata.HasConstant && IsFrameworkMetadata(metadata.DeclaringType))
            {
                // Metadata literals have no storage or initializer. Framework storage still goes
                // through the bindings that serve ordinary field instructions.
                return metadata.DeclaringType.IsEnum ? BoxReflectedConstant(vm, type, metadata.Constant) : metadata.Constant;
            }
            var site = new FieldReference(metadata.Name, metadata.FieldType, field.DeclaringType);
            var value = vm.ReadField(site, scope, receiver);
            return type.IsValueType ? vm.Copy(value) : value;
        }

        // Preserve the actual declaring type, including the arguments of an inherited generic base.
        private static MethodReference MemberSite(MethodDefinition definition, TypeReference owner)
        {
            if (owner is not GenericInstanceType && !IsFrameworkMetadata(definition.DeclaringType))
            {
                return definition;
            }

            var site = new MethodReference(definition.Name, definition.ReturnType, owner)
            {
                HasThis = definition.HasThis,
                ExplicitThis = definition.ExplicitThis,
                CallingConvention = definition.CallingConvention
            };
            foreach (var p in definition.Parameters)
            {
                site.Parameters.Add(new ParameterDefinition(p.ParameterType));
            }
            foreach (var parameter in definition.GenericParameters)
            {
                site.GenericParameters.Add(new GenericParameter(parameter.Name, site));
            }

            return site;
        }

        private static object? InvokeMember(ManagedVm vm, MethodDefinition method, TypeReference owner, object? target, object?[] values,
            TypeReference[]? typeArguments = null, ReflectedInvocation invocation = default)
        {
            if (IsOpen(vm, owner) || (method.HasGenericParameters && (typeArguments == null || typeArguments.Any(t => IsOpen(vm, t)))))
            {
                throw new InvalidOperationException("Cannot invoke a method with unbound generic parameters.");
            }
            CheckTarget(vm, method.IsStatic, target, owner);
            if (values.Length != method.Parameters.Count)
            {
                throw new TargetParameterCountException();
            }

            var site = ReflectedSite(method, owner, typeArguments);
            return InvokeReflected(vm, method, site, owner, typeArguments, target, values, invocation: invocation);
        }

        private static object? ConstructReflected(ManagedVm vm, BclMethod function, object?[] values,
            ReflectedInvocation invocation = default)
        {
            var method = function.Metadata;
            var owner = function.DeclaringType;
            if (method.IsStatic || method.DeclaringType.IsAbstract)
            {
                throw new MemberAccessException();
            }
            if (IsOpen(vm, owner))
            {
                throw new InvalidOperationException("Cannot construct a type with unbound generic parameters.");
            }
            if (ReflectedBoxingNotSupported(vm, owner))
            {
                throw new TargetException($"Cannot box a constructed '{owner.FullName}'.");
            }

            var site = ReflectedSite(method, owner, function.MethodArguments);
            return InvokeReflected(vm, method, site, owner, function.MethodArguments, null, values,
                construct: true, invocation: invocation);
        }

        private static MethodReference ReflectedSite(MethodDefinition method, TypeReference owner, TypeReference[]? typeArguments)
        {
            var site = MemberSite(method, owner);
            if (typeArguments == null)
            {
                return site;
            }

            var closed = new GenericInstanceMethod(site);
            foreach (var argument in typeArguments)
            {
                closed.GenericArguments.Add(argument);
            }

            return closed;
        }

        private static bool PropertyOperation(ManagedVm vm, MethodReference site, BclProperty property, object?[] args, out object? result)
        {
            result = null;
            var owner = property.DeclaringType;
            var metadata = property.Metadata;
            BclMethod? Accessor(MethodDefinition? m, bool nonPublic) =>
                m != null && (nonPublic || m.IsPublic) ? new BclMethod(m, owner, property.ReflectedType) : null;
            switch (site.Name)
            {
                case "get_Name": result = metadata.Name; return true;
                case "get_DeclaringType": result = new BclType(owner); return true;
                case "get_ReflectedType": result = new BclType(property.ReflectedType); return true;
                case "get_PropertyType": result = new BclType(vm.ResolveType(metadata.PropertyType, GenericContext.For(owner))); return true;
                case "get_Attributes": result = (int)metadata.Attributes; return true;
                case "get_MemberType": result = (int)MemberTypes.Property; return true;
                case "get_IsSpecialName": result = metadata.IsSpecialName; return true;
                case "get_CanRead": result = property.Getter != null; return true;
                case "get_CanWrite": result = property.Setter != null; return true;
                case "get_GetMethod": result = Accessor(property.Getter, true); return true;
                case "get_SetMethod": result = Accessor(property.Setter, true); return true;
                case "GetGetMethod": result = Accessor(property.Getter, args is [true]); return true;
                case "GetSetMethod": result = Accessor(property.Setter, args is [true]); return true;
                case "GetAccessors":
                    MethodDefinition?[] methods = [property.Getter, property.Setter, .. metadata.OtherMethods.Select(property.VisibleAccessor)];
                    var available = methods.Select(m => Accessor(m, args is [true])).OfType<BclMethod>().ToArray();
                    var accessors = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, available.Length);
                    for (int i = 0; i < available.Length; i++)
                    {
                        accessors.SetValue(available[i], i);
                    }

                    result = accessors; return true;
                case "GetRawConstantValue" or "GetConstantValue":
                    if (!metadata.HasConstant)
                    {
                        throw new InvalidOperationException("The property has no metadata constant.");
                    }

                    var constant = metadata.Constant;
                    var scope = GenericContext.For(owner);
                    var type = vm.ResolveType(metadata.PropertyType, scope);
                    result = site.Name == "GetRawConstantValue" ? constant : BoxReflectedConstant(vm, type, constant);
                    return true;
                case "GetValue" when args is [_] or [_, null or object[]] or [_, int, _, null or object[], null or System.Globalization.CultureInfo]:
                    var getter = property.Getter ?? throw new ArgumentException($"Property '{metadata.Name}' has no getter.");
                    var parameters = args.Length switch { 2 => args[1], 5 => args[3], _ => null };
                    // CoreCLR's PropertyInfo getter invokes its accessor with a null culture.
                    result = InvokeMember(vm, getter, owner, args[0], (object?[]?)parameters ?? [],
                        invocation: args.Length == 5 ? InvocationOptions(args, 1, passCulture: false) : default);
                    return true;
                case "SetValue" when args is [_, _] or [_, _, null or object[]] or [_, _, int, _, null or object[], null or System.Globalization.CultureInfo]:
                    var setter = property.Setter ?? throw new ArgumentException($"Property '{metadata.Name}' has no setter.");
                    var indexes = args.Length switch { 3 => args[2], 6 => args[4], _ => null };
                    InvokeMember(vm, setter, owner, args[0], [.. (object?[]?)indexes ?? [], args[1]],
                        invocation: args.Length == 6 ? InvocationOptions(args, 2) : default);
                    return true;
                default: return false;
            }
        }

        private static ReflectedInvocation InvocationOptions(object?[] args, int flagIndex, bool passCulture = true) =>
            args.Length == flagIndex ? default : new((BindingFlags)(int)args[flagIndex]!, args[flagIndex + 1],
                passCulture ? (System.Globalization.CultureInfo?)args[^1] : null);

        private static object? BoxReflectedConstant(ManagedVm vm, TypeReference type, object? value)
        {
            if (value == null || IsBoundEnumType(type))
            {
                return BoxBoundEnum(value, type);
            }

            return (vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is { IsEnum: true } enumeration
                ? new GuestEnum(type, enumeration, value) : value;
        }

        private static void CheckTarget(ManagedVm vm, bool isStatic, object? target, TypeReference declaringType)
        {
            if (!isStatic && !vm.IsInstance(target, declaringType, GenericContext.Empty))
            {
                throw new TargetException("Object does not match the declaring guest type.");
            }
        }

    }
}
