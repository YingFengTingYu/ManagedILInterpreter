using System.Globalization;
using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private readonly record struct ReflectedInvocation(BindingFlags Flags, object? Binder, CultureInfo? Culture);
        private readonly record struct ReflectedCopyBack(object? Value);

        private static object? InvokeReflected(ManagedVm vm, MethodDefinition? method, MethodReference site,
            TypeReference owner, TypeReference[]? typeArguments, object? target, object?[] values, bool construct = false,
            bool mappedVirtual = false, ReflectedInvocation invocation = default)
        {
            var scope = GenericContext.For(owner) with { Methods = typeArguments ?? [] };
            return InvokeReflected(vm, method ?? site, scope, values, inputs =>
            {
                if (construct)
                {
                    return vm.NewObject(site, GenericContext.Empty, inputs);
                }
                if (method is { IsStatic: true, IsAbstract: true, DeclaringType.IsInterface: true })
                {
                    throw new BadImageFormatException($"Static abstract interface method '{method.FullName}' requires a constrained call.");
                }

                bool virtualCall = site.HasThis && (method?.IsVirtual ?? mappedVirtual);
                return vm.Call(site, GenericContext.Empty, target, inputs, virtualCall, reflectedDefinition: method);
            }, invocation);
        }

        private static object? InvokeReflected(ManagedVm vm, MethodReference signature, GenericContext scope,
            object?[] values, Func<object?[], object?> invoke, ReflectedInvocation invocation = default)
        {
            var returnType = vm.ResolveType(signature.ReturnType, scope);
            var resultType = (returnType as ByReferenceType)?.ElementType ?? returnType;
            if (ReflectedBoxingNotSupported(vm, resultType))
            {
                throw new NotSupportedException($"Cannot box the reflected result of type '{resultType.FullName}'.");
            }
            if (values.Length != signature.Parameters.Count)
            {
                throw new TargetParameterCountException();
            }

            var inputs = new object?[values.Length];
            ReflectedCopyBack?[]? copyBack = null;
            for (int i = 0; i < inputs.Length; i++)
            {
                var metadata = signature.Parameters[i];
                var parameter = vm.ResolveType(metadata.ParameterType, scope);
                var address = parameter as ByReferenceType;
                var expected = address?.ElementType ?? parameter;
                var supplied = values[i];
                bool defaulted = ReferenceEquals(supplied, Missing.Value);
                if (defaulted)
                {
                    supplied = ParameterDefault(vm, metadata, scope);
                    if (ReferenceEquals(supplied, DBNull.Value))
                    {
                        throw new ArgumentException("Missing parameter has no default value.");
                    }
                }
                object? value = ConvertReflectedValue(vm, supplied, parameter, invocation, out var replacement, i);
                if (address == null && (defaulted || replacement.HasValue))
                {
                    (copyBack ??= new ReflectedCopyBack?[values.Length])[i] = replacement ?? new(BoxReflectedValue(value, parameter));
                }
                // Reflection copies a ref argument to temporary storage. An escaping exception
                // unwinds that storage before the caller gets its original parameter array back.
                inputs[i] = address == null ? value : new VmReference(() => value,
                    updated => value = vm.ConvertValue(updated, expected, GenericContext.Empty), expected);
            }

            var result = IlMachine.InvokeReflected(() =>
            {
                var outcome = invoke(inputs);
                if (returnType is ByReferenceType)
                {
                    var returned = (outcome as VmReference ?? throw new NullReferenceException()).Value;
                    outcome = resultType.IsValueType ? vm.Copy(returned) : returned;
                }
                return BoxReflectedValue(outcome, resultType);
            }, invocation.Flags);
            var arrayElement = vm.ArrayElementType(values);
            for (int i = 0; i < inputs.Length; ++i)
            {
                object? value;
                if (inputs[i] is VmReference address)
                {
                    value = BoxReflectedValue(address.Value, address.ElementType!);
                }
                else if (copyBack?[i] is { } replacement)
                {
                    value = replacement.Value;
                }
                else
                {
                    continue;
                }

                if (value != null && arrayElement != null && !vm.IsInstance(value, arrayElement, GenericContext.Empty))
                {
                    throw new ArrayTypeMismatchException();
                }
                values[i] = value;
            }
            return result;
        }

        private static object? BoxReflectedValue(object? value, TypeReference type) =>
            BoxBoundEnum(value, ManagedVm.NullableElement(type) ?? type);

        private static bool ReflectedBoxingNotSupported(ManagedVm vm, TypeReference type) =>
            type.MetadataType == MetadataType.TypedByReference || type.IsValueType && IsByRefLike(vm, type);

        private static object? ConvertReflectedValue(ManagedVm vm, object? supplied, TypeReference parameter,
            ReflectedInvocation invocation, out ReflectedCopyBack? copyBack, int? argumentIndex = null)
        {
            var address = parameter as ByReferenceType;
            var expected = address?.ElementType ?? parameter;
            var nullable = ManagedVm.NullableElement(expected);
            copyBack = null;
            if (TryConvertReflectedValue(vm, supplied, expected, address != null, out var value, out bool assignable))
            {
                if (assignable && address == null && nullable != null)
                {
                    copyBack = new(BoxReflectedValue(value, expected));
                }
                return value;
            }
            if ((invocation.Flags & BindingFlags.ExactBinding) == 0 && invocation.Binder is { } binder &&
                !IsDefaultBinder(binder))
            {
                supplied = CallBinder(vm, binder, "ChangeType", [supplied, InternType(vm, new BclType(parameter)), invocation.Culture]);
                if (TryConvertReflectedValue(vm, supplied, expected, address != null, out value, out assignable))
                {
                    if (assignable && address == null)
                    {
                        // The caller gets the binder's original box after a successful invocation.
                        copyBack = new(nullable == null ? supplied : BoxReflectedValue(value, expected));
                    }
                    return value;
                }
            }
            throw new ArgumentException(argumentIndex is { } index
                ? $"Argument {index} does not match '{parameter.FullName}'."
                : $"Value does not match field type '{parameter.FullName}'.");
        }

        private static bool TryConvertReflectedValue(ManagedVm vm, object? supplied, TypeReference expected,
            bool byReference, out object? value, out bool assignable)
        {
            assignable = supplied != null && vm.IsInstance(supplied, expected, GenericContext.Empty);
            if (supplied == null)
            {
                if (ReflectedBoxingNotSupported(vm, expected))
                {
                    throw new NotSupportedException($"Cannot box a reflected argument of type '{expected.FullName}'.");
                }
                value = IsBoundEnumType(expected) ? 0 : vm.Default(expected, GenericContext.Empty);
                return true;
            }
            if (assignable)
            {
                value = vm.ConvertValue(supplied, expected, GenericContext.Empty);
                return true;
            }
            if (!byReference && ManagedVm.NullableElement(expected) == null)
            {
                var storage = vm.ReflectedArgumentStorage(expected);
                var number = supplied switch
                {
                    GuestEnum item => item.Value,
                    BoundEnumConstant item => item.Number,
                    _ => supplied
                };
                if (storage.IsPrimitive && (vm.IsInstance(number, storage, GenericContext.Empty) ||
                    CanWidenArgument(number, storage.MetadataType)))
                {
                    var converted = vm.ConvertValue(number, storage, GenericContext.Empty);
                    value = IsBoundEnumType(expected) ? converted : vm.ConvertValue(converted, expected, GenericContext.Empty);
                    return true;
                }
            }
            value = null;
            return false;
        }

        private static bool CanWidenArgument(object source, MetadataType destination) => source switch
        {
            sbyte => destination is MetadataType.Int16 or MetadataType.Int32 or MetadataType.Int64
                or MetadataType.Single or MetadataType.Double,
            byte => destination is MetadataType.Char or MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32
                or MetadataType.UInt32 or MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Single or MetadataType.Double,
            char or ushort => destination is MetadataType.Char or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32
                or MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Single or MetadataType.Double,
            short => destination is MetadataType.Int32 or MetadataType.Int64 or MetadataType.Single or MetadataType.Double,
            int => destination is MetadataType.Int64 or MetadataType.Single or MetadataType.Double,
            uint => destination is MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Single or MetadataType.Double,
            long or ulong => destination is MetadataType.Single or MetadataType.Double,
            float => destination == MetadataType.Double,
            _ => false
        };
    }

    internal partial class ManagedVm
    {
        internal TypeReference ReflectedArgumentStorage(TypeReference expected) => ManagedBcl.IsBoundEnumType(expected)
            ? expected.Module.TypeSystem.Int32
            : FindGuestType(expected) is { IsEnum: true } enumeration ? EnumStorage(enumeration) : expected;

        private bool TryInvokeFrameworkInterfaceTarget(MethodDefinition method, TypeReference owner,
            IReadOnlyList<TypeReference> methodArguments, object? receiver, object?[] values, out object? result)
        {
            result = null;
            if (!method.HasOverrides) return false;
            var runtime = method.IsStatic ? owner : receiver == null ? null : ManagedBcl.RuntimeTypeOf(this, owner.Module, receiver);
            if (runtime == null) return false;

            foreach (var overridden in method.Overrides)
            {
                Tick();
                var contract = ResolveType(overridden.DeclaringType, GenericContext.For(owner));
                var definition = ManagedBcl.FrameworkInterfaceDefinition(contract);
                var slot = definition?.Methods.FirstOrDefault(candidate => candidate.IsStatic == method.IsStatic && candidate.IsVirtual && candidate.Name == overridden.Name &&
                    MatchesSignature(candidate, GenericContext.Empty, overridden, GenericContext.Empty));
                // The contract adapter is usable only when this receiver maps its slot to this exact body.
                if (slot == null || ResolveInterfaceMappingSlot(slot, contract, runtime) is not { } implementation ||
                    implementation.Method != method || TypeKey(implementation.Type) != TypeKey(owner))
                {
                    continue;
                }

                var context = GenericContext.For(contract) with { Methods = methodArguments };
                MethodReference site = overridden;
                if (overridden.HasGenericParameters)
                {
                    var closed = new GenericInstanceMethod(overridden);
                    foreach (var argument in methodArguments)
                    {
                        closed.GenericArguments.Add(argument);
                    }
                    site = closed;
                }
                var closedSite = CloseForBinding(site, contract, context);
                if (method.IsStatic
                    ? ManagedBcl.TryFrameworkStaticInterface(this, runtime, closedSite, values, out result)
                    : ManagedBcl.TryInvoke(this, closedSite, context, receiver, values, false, out result))
                {
                    return true;
                }
            }
            return false;
        }
    }

    internal static partial class IlMachine
    {
        internal static object? InvokeReflected(Func<object?> invoke, BindingFlags flags = BindingFlags.Default)
        {
            if ((flags & (BindingFlags)0x02000000 /* DoNotWrapExceptions */) != 0)
            {
                return invoke();
            }

            using var boundary = new ExceptionBoundary();
            try
            {
                return invoke();
            }
            catch (Exception ex) when (Catchable(ex))
            {
                throw new TargetInvocationException(ex);
            }
        }
    }
}
