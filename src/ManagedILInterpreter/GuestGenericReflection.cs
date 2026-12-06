using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // IL signatures compare parameters by position. Reflection also distinguishes their declaring members.
        internal static string ReflectionKey(TypeReference type) => type switch
        {
            GenericParameter { Owner: MethodReference method } p => ManagedVm.TypeKey(method.DeclaringType)
                + ":" + method.FullName + "``" + method.GenericParameters.Count + ":!!" + p.Position,
            GenericParameter { Owner: TypeReference owner } p => ManagedVm.TypeKey(owner) + ":!" + p.Position,
            GenericInstanceType instance => ManagedVm.TypeKey(instance.ElementType) + "<"
                + string.Join(",", instance.GenericArguments.Select(ReflectionKey)) + ">",
            ArrayType array => ReflectionKey(array.ElementType) + (array.IsVector ? "[]" : array.Rank == 1
                ? "[*]" : "[" + new string(',', array.Rank - 1) + "]"),
            ByReferenceType byRef => ReflectionKey(byRef.ElementType) + "&",
            PointerType pointer => ReflectionKey(pointer.ElementType) + "*",
            // RuntimeType identity retains only managed vs unmanaged. IL call sites keep their original convention.
            FunctionPointerType pointer => (UnmanagedFunctionPointer(pointer) ? "unmanaged(" : "managed(") +
                string.Join(",", pointer.Parameters.Select(p => ReflectionKey(p.ParameterType))) + ")->" + ReflectionKey(pointer.ReturnType),
            _ => ManagedVm.TypeKey(type)
        };

        private static bool IsOpen(ManagedVm vm, TypeReference type) => type switch
        {
            GenericParameter => true,
            GenericInstanceType instance => instance.GenericArguments.Any(t => IsOpen(vm, t)),
            FunctionPointerType pointer => IsOpen(vm, pointer.ReturnType) || pointer.Parameters.Any(p => IsOpen(vm, p.ParameterType)),
            TypeSpecification specification => IsOpen(vm, specification.ElementType),
            _ => type.HasGenericParameters || vm.FindGuestType(type)?.HasGenericParameters == true ||
                type.FullName.Contains('`') && FrameworkTypeDefinition(type)?.HasGenericParameters == true
        };

        private static bool ReflectGenericType(ManagedVm vm, MethodReference site, BclType descriptor, TypeDefinition? metadata,
            object?[] args, out object? result)
        {
            result = null;
            var type = descriptor.Metadata;
            var instance = type as GenericInstanceType;
            var open = instance?.ElementType ?? type;
            var isDefinition = type is not (TypeSpecification or GenericParameter) && (metadata ?? type).HasGenericParameters;
            switch (site.Name)
            {
                case "get_IsGenericType": result = isDefinition || instance != null; return true;
                case "get_IsGenericTypeDefinition": result = isDefinition; return true;
                case "get_IsConstructedGenericType": result = instance != null; return true;
                case "get_ContainsGenericParameters": result = IsOpen(vm, type); return true;
                case "get_IsGenericParameter": result = type is GenericParameter; return true;
                case "get_IsGenericMethodParameter": result = type is GenericParameter { Type: GenericParameterType.Method }; return true;
                case "get_IsGenericTypeParameter": result = type is GenericParameter { Type: GenericParameterType.Type }; return true;
                case "get_DeclaringMethod" when site.FullName == "System.Reflection.MethodBase System.Type::get_DeclaringMethod()":
                    if (type is not GenericParameter genericParameter) throw new InvalidOperationException();
                    if (genericParameter.Owner is MethodReference declaringMethod)
                    {
                        var owner = vm.MetadataMethod(declaringMethod, GenericContext.Empty, frameworkMetadata: true)
                            ?? throw new MissingMethodException(declaringMethod.FullName);
                        result = new BclMethod(owner.Method, owner.Type, owner.Type);
                    }
                    return true;
                case "get_GenericParameterPosition":
                    result = (type as GenericParameter ?? throw new InvalidOperationException()).Position;
                    return true;
                case "get_GenericParameterAttributes":
                    result = (int)(type as GenericParameter ?? throw new InvalidOperationException()).Attributes;
                    return true;
                case "GetGenericParameterConstraints":
                    if (descriptor.EmitType?.Name == "GenericTypeParameterBuilder") throw new InvalidOperationException();
                    var parameter = type as GenericParameter ?? throw new InvalidOperationException();
                    result = TypeArray(vm, site, parameter.Constraints.Select(c => vm.ResolveType(c.ConstraintType, GenericContext.Empty)));
                    return true;
                case "GetGenericArguments":
                case "get_GenericTypeArguments":
                    IEnumerable<TypeReference> arguments = instance != null ? instance.GenericArguments
                        : isDefinition && site.Name == "GetGenericArguments" ? (metadata ?? type).GenericParameters : [];
                    result = TypeArray(vm, site, arguments, emitParameters: descriptor.EmitType != null);
                    return true;
                case "GetGenericTypeDefinition":
                    if (!isDefinition && instance == null)
                    {
                        throw new InvalidOperationException("Expected a generic type.");
                    }
                    result = descriptor.EmitGenericDefinition ?? (isDefinition && descriptor.EmitType != null
                        ? descriptor : new BclType(metadata ?? ReflectedTokenType(vm, open)));
                    return true;
                case "MakeGenericType" when args.Length == 1:
                    if (!isDefinition)
                    {
                        throw new InvalidOperationException("Expected a generic type definition.");
                    }
                    if (metadata is null)
                    {
                        throw new VmFaultException($"Generic type definition metadata is unavailable for '{type.FullName}'.");
                    }
                    var types = ReadTypeArguments(vm, args[0], metadata.GenericParameters.Count);
                    bool projected = descriptor.EmitType != null || HasEmitTypeArgument(args[0]);
                    if (!projected && SameParameters(types, metadata.GenericParameters))
                    {
                        result = new BclType(metadata);
                        return true;
                    }
                    if (!projected) ValidateConstraints(vm, metadata.GenericParameters, types, new GenericContext(types, []));
                    var constructed = new GenericInstanceType(metadata);
                    foreach (var argument in types)
                    {
                        constructed.GenericArguments.Add(argument);
                    }
                    result = projected ? EmitGenericProjection(site.Module, constructed, descriptor) : new BclType(constructed);
                    return true;
                default: return false;
            }
        }

        private static bool ReflectGenericMethod(ManagedVm vm, MethodReference site, BclMethod function, object?[] args,
            out object? result)
        {
            result = null;
            var parameters = function.Metadata.GenericParameters;
            var isGeneric = parameters.Count != 0;
            switch (site.Name)
            {
                case "get_IsGenericMethod": result = isGeneric; return true;
                case "get_IsGenericMethodDefinition": result = isGeneric && function.MethodArguments is null; return true;
                case "get_ContainsGenericParameters":
                    result = IsOpen(vm, function.DeclaringType) || (isGeneric && (function.MethodArguments == null
                        || function.MethodArguments.Any(t => IsOpen(vm, t))));
                    return true;
                case "GetGenericArguments":
                    result = TypeArray(vm, site, function.MethodArguments is { } types ? types : parameters,
                        emitParameters: function.EmitType != null);
                    return true;
                case "GetGenericMethodDefinition":
                    if (!isGeneric)
                    {
                        throw new InvalidOperationException("Expected a generic method.");
                    }
                    result = function.EmitGenericDefinition ?? (function with { MethodArguments = null });
                    return true;
                case "MakeGenericMethod" when args.Length == 1:
                    if (!isGeneric || function.MethodArguments != null)
                    {
                        throw new InvalidOperationException("Expected a generic method definition.");
                    }
                    var arguments = ReadTypeArguments(vm, args[0], parameters.Count);
                    bool projected = function.EmitType != null || HasEmitTypeArgument(args[0]);
                    // CoreCLR canonicalizes a method instantiated with its own parameters back to
                    // its definition on unshared declaring types. On a reference-shared generic
                    // declaring type the open constructed method retains its instantiation.
                    if (!projected && SameParameters(arguments, parameters) && (function.DeclaringType is not GenericInstanceType declaring
                        || declaring.GenericArguments.All(t => t.IsValueType)))
                    {
                        result = function;
                        return true;
                    }
                    var context = GenericContext.For(function.DeclaringType) with { Methods = arguments };
                    if (!projected) ValidateConstraints(vm, parameters, arguments, context);
                    result = function with
                    {
                        MethodArguments = arguments,
                        EmitType = projected ? EmitProjectionType(site.Module, "MethodBuilderInstantiation") : null,
                        EmitGenericDefinition = projected ? function : null
                    };
                    return true;
                default: return false;
            }
        }

        private static bool SameParameters(TypeReference[] actual, IList<GenericParameter> parameters) =>
            actual.Select(ReflectionKey).SequenceEqual(parameters.Select(ReflectionKey));

        private static string SignatureTypeName(TypeReference type) => type switch
        {
            ByReferenceType byRef => SignatureTypeName(byRef.ElementType) + " ByRef",
            ArrayType array => SignatureTypeName(array.ElementType) + array.FullName[array.ElementType.FullName.Length..],
            PointerType pointer => SignatureTypeName(pointer.ElementType) + "*",
            _ when type.IsPrimitive || type.MetadataType == MetadataType.Void => type.Name,
            _ => ReflectionDisplayName(type)
        };

        private static string ReflectionDisplayName(TypeReference type) => type switch
        {
            FunctionPointerType pointer => ReflectionDisplayName(pointer.ReturnType) + "(" +
                string.Join(", ", pointer.Parameters.Select(p => ReflectionDisplayName(p.ParameterType))) + ")",
            GenericParameter parameter => parameter.Name,
            ArrayType a => ReflectionDisplayName(a.ElementType) + (a.IsVector ? "[]" : a.Rank == 1 ? "[*]" : "[" + new string(',', a.Rank - 1) + "]"),
            PointerType p => ReflectionDisplayName(p.ElementType) + "*",
            ByReferenceType r => ReflectionDisplayName(r.ElementType) + "&",
            GenericInstanceType generic => generic.ElementType.FullName.Replace('/', '+') + "["
                + string.Join(",", generic.GenericArguments.Select(ReflectionDisplayName)) + "]",
            _ when type.HasGenericParameters => type.FullName.Replace('/', '+') + "["
                + string.Join(",", type.GenericParameters.Select(p => p.Name)) + "]",
            _ => type.FullName.Replace('/', '+')
        };

        private static Array TypeArray(ManagedVm vm, MethodReference site, IEnumerable<TypeReference> types, bool emitParameters = false) =>
            TypeArray(vm, ((ArrayType)site.ReturnType).ElementType, types, emitParameters: emitParameters);

        private static Array TypeArray(ManagedVm vm, TypeReference element, IEnumerable<TypeReference> types, bool shareEmpty = true,
            bool emitParameters = false)
        {
            var elements = types.ToArray();
            if (shareEmpty && elements.Length == 0) return vm.EmptyArray(element, GenericContext.Empty);
            var result = vm.NewArray(element, GenericContext.Empty, elements.Length);
            for (int i = 0; i < elements.Length; i++)
            {
                var builder = emitParameters ? EmitParameterDescriptor(elements[i]) : null;
                result.SetValue(builder ?? InternType(vm, new BclType(elements[i])), i);
            }
            return result;
        }

        private static TypeReference[] ReadTypeArguments(ManagedVm vm, object? input, int arity)
        {
            if (input is null)
            {
                throw new ArgumentNullException("typeArguments");
            }
            if (input is not Array { Rank: 1 } array || array.Length != arity)
            {
                throw new ArgumentException($"Expected {arity} generic arguments.", "typeArguments");
            }
            var arguments = new TypeReference[arity];
            var remaining = 4096;
            for (int i = 0; i < arity; ++i)
            {
                var argument = (array.GetValue(i) as BclType)?.Metadata ?? throw new ArgumentNullException("typeArguments");
                CheckShape(argument, 0);
                if (InvalidGenericArgument(vm, argument))
                {
                    throw new ArgumentException($"'{argument.FullName}' cannot be used as a generic argument.");
                }
                arguments[i] = argument;
            }
            return arguments;

            // Guest code can feed the result of MakeGenericType back into itself.
            void CheckShape(TypeReference t, int depth)
            {
                if (depth >= 64 || --remaining < 0)
                {
                    throw new VmLimitException("Reflected generic type is too complex.");
                }
                vm.Tick();
                if (t is GenericInstanceType instance)
                {
                    foreach (var item in instance.GenericArguments)
                    {
                        CheckShape(item, depth + 1);
                    }
                }
                else if (t is TypeSpecification specification)
                {
                    CheckShape(specification.ElementType, depth + 1);
                }
            }
        }

        internal static bool InvalidGenericArgument(ManagedVm vm, TypeReference argument) =>
            argument is ByReferenceType or PointerType or FunctionPointerType || argument.MetadataType is MetadataType.Void or MetadataType.TypedByReference
            || IsByRefLike(vm, argument);

        internal static bool IsByRefLike(ManagedVm vm, TypeReference argument) =>
            (vm.FindGuestType(argument) ?? FrameworkTypeDefinition(argument))?.CustomAttributes.Any(
                a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute"
                && PackageAssemblies.IsFramework(PackageAssemblies.Scope(a.AttributeType))) == true || IsFrameworkByRefLike(argument);

        private static bool IsFrameworkByRefLike(TypeReference argument) => argument is not GenericParameter
            && PackageAssemblies.IsFramework(PackageAssemblies.Scope(argument)) && OpenName(argument) is
                "System.Span`1" or "System.ReadOnlySpan`1" or "System.ArgIterator" or "System.RuntimeArgumentHandle";
    }
}
