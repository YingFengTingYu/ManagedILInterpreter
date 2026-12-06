using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Array constructors are synthesized by the CLR. The other signatures below expose
        // existing VM bindings through reflection without consulting the host's member tables.
        private sealed record MappedMethod(MethodReference Site, TypeReference Reflected, bool IsGetter = false, bool IsVirtual = true,
            bool IsPublic = true, bool IsFamily = false)
        {
            internal bool IsConstructor => Site.Name == ".ctor";
            public bool Equals(MappedMethod? other) => other is not null && Site.HasThis == other.Site.HasThis &&
                Site.FullName == other.Site.FullName && ReflectionKey(Reflected) == ReflectionKey(other.Reflected);
            public override int GetHashCode() => HashCode.Combine(Site.FullName, ReflectionKey(Reflected));
        }

        private sealed record MappedParameter(MappedMethod Method, int Index);

        private static bool TryMappedMember(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (TryBoundLookup(vm, site, target, args, out result))
            {
                return true;
            }
            if (target is BclType { Metadata: ArrayType arrayType } && site.DeclaringType.FullName == "System.Type" &&
                site.Name is "GetMethod" or "GetMethods")
            {
                return FindArrayMethods(vm, site, arrayType, args, out result);
            }

            if (target is BclType { Metadata: ArrayType shape } && site.DeclaringType.FullName == "System.Type" &&
                site.Name is "GetConstructor" or "GetConstructors")
            {
                if (MemberLookup.From(site, args) is not { } query)
                {
                    return false;
                }

                var matches = BuildArrayConstructors(shape).Where(m => query.Accept(m.Site.Name, true, false, false, false) &&
                    query.AcceptParameters(vm, m.Site, GenericContext.Empty)).Cast<object>().ToList();
                if (site.Name == "GetConstructors")
                {
                    var array = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, matches.Count);
                    for (int i = 0; i < matches.Count; i++)
                    {
                        array.SetValue(matches[i], i);
                    }

                    result = array;
                }
                else if (query.HasSignature)
                {
                    result = SelectLookupMember(vm, site, query, matches);
                }
                else
                {
                    result = SingleLookupMember(query, matches);
                }
                return true;
            }
            if (target is MappedParameter parameterInfo && site.DeclaringType.FullName == "System.Reflection.ParameterInfo")
            {
                var p = parameterInfo.Method.Site.Parameters[parameterInfo.Index];
                switch (site.Name)
                {
                    case "get_Name": result = string.IsNullOrEmpty(p.Name) ? null : p.Name; return true;
                    case "get_ParameterType": result = new BclType(p.ParameterType); return true;
                    case "get_Position": result = parameterInfo.Index; return true;
                    case "get_Member": result = parameterInfo.Method; return true;
                    case "get_IsOut": result = p.IsOut; return true;
                    case "get_IsIn": result = p.IsIn; return true;
                    case "get_IsOptional": result = p.IsOptional; return true;
                    case "get_HasDefaultValue": result = p.HasConstant; return true;
                    case "get_DefaultValue" or "get_RawDefaultValue":
                        result = ParameterDefault(vm, p, GenericContext.Empty, site.Name == "get_RawDefaultValue"); return true;
                    case "get_Attributes": result = (int)p.Attributes; return true;
                    case "get_MetadataToken" when parameterInfo.Method.IsConstructor: result = 0x08000000; return true;
                    default: return false;
                }
            }
            if (target is not MappedMethod mapped)
            {
                return false;
            }

            var method = mapped.Site;
            switch (site.Name)
            {
                case "get_Name": result = method.Name; return true;
                case "get_IsStatic": result = !method.HasThis; return true;
                case "get_IsVirtual": result = mapped.IsVirtual; return true;
                case "get_IsGenericMethod" or "get_IsGenericMethodDefinition" or "get_ContainsGenericParameters": result = false; return true;
                case "GetGenericArguments": result = TypeArray(vm, site, []); return true;
                case "get_IsPublic": result = mapped.IsPublic; return true;
                case "get_IsFamily": result = mapped.IsFamily; return true;
                case "get_IsPrivate": result = !mapped.IsPublic && !mapped.IsFamily; return true;
                case "get_MemberType": result = (int)(mapped.IsConstructor ? MemberTypes.Constructor : MemberTypes.Method); return true;
                case "get_IsConstructor": result = mapped.IsConstructor; return true;
                case "get_MetadataToken" when mapped.IsConstructor || method.DeclaringType is ArrayType:
                    result = (int)TokenType.Method; return true;
                case "get_DeclaringType": result = new BclType(method.DeclaringType); return true;
                case "get_ReflectedType": result = new BclType(mapped.Reflected); return true;
                case "get_ReturnType": result = new BclType(method.ReturnType); return true;
                case "GetParameters":
                    var items = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, method.Parameters.Count);
                    for (int i = 0; i < items.Length; i++)
                    {
                        items.SetValue(new MappedParameter(mapped, i), i);
                    }

                    result = items; return true;
                case "Invoke" when args is [_, null or object[]] or [_, int, _, null or object[], null or System.Globalization.CultureInfo]:
                    var receiver = args[0];
                    var values = (object?[]?)args[args.Length == 2 ? 1 : 3] ?? [];
                    CheckTarget(vm, !method.HasThis, receiver, method.DeclaringType);
                    if (values.Length != method.Parameters.Count)
                    {
                        throw new TargetParameterCountException();
                    }
                    if (!mapped.IsPublic && method.DeclaringType.FullName == "System.Enum" && method.Name == "GetValue")
                    {
                        result = receiver is GuestEnum enumeration ? enumeration.Value : throw new TargetException("Expected a package-local enum.");
                        return true;
                    }
                    result = InvokeReflected(vm, null, method, method.DeclaringType, null, receiver, values,
                        mappedVirtual: mapped.IsVirtual, invocation: args.Length == 2 ? default : InvocationOptions(args, 1));
                    return true;
                case "Invoke" when mapped.IsConstructor &&
                    args is [null or object[]] or [int, _, null or object[], null or System.Globalization.CultureInfo]:
                    if (mapped.Site.DeclaringType.FullName == "System.ValueType")
                    {
                        throw new MemberAccessException("Cannot construct the abstract type System.ValueType.");
                    }
                    var inputs = (object?[]?)args[args.Length == 1 ? 0 : 2] ?? [];
                    var invocation = args.Length == 1 ? default : InvocationOptions(args, 0);
                    result = mapped.Reflected is ArrayType { IsVector: true } array
                        ? InvokeReflected(vm, method, GenericContext.Empty, inputs, lengths => CreateNestedArray(vm, array, lengths), invocation)
                        : InvokeReflected(vm, null, method, method.DeclaringType, null, null, inputs, construct: true, invocation: invocation);
                    return true;
                default: return false;
            }
        }

        private static Array CreateNestedArray(ManagedVm vm, ArrayType array, object?[] lengths)
        {
            long layer = 1, total = 0;
            foreach (var argument in lengths)
            {
                if (argument is not int size)
                {
                    throw new ArgumentException("Array lengths must be integers.");
                }

                if (size < 0)
                {
                    throw new OverflowException();
                }

                layer *= size;
                total += layer;
                if (total > MaxCollectionLength)
                {
                    throw new VmLimitException("Jagged array exceeds the mod size limit.");
                }
            }
            return Allocate(array, 0);

            Array Allocate(ArrayType shape, int level)
            {
                vm.Tick();
                var result = vm.NewArray(shape.ElementType, GenericContext.Empty, (int)lengths[level]!);
                if (level + 1 < lengths.Length)
                {
                    for (int i = 0; i < result.Length; ++i)
                    {
                        result.SetValue(Allocate((ArrayType)shape.ElementType, level + 1), i);
                    }
                }

                return result;
            }
        }
    }
}
