using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        // Constraint checks use declared metadata relationships, including framework interfaces.
        // Reflection's nullable cast from T to Nullable<T> is not a type constraint conversion.
        internal bool IsClosedConstraintAssignable(TypeReference argument, TypeReference constraint) =>
            NullableElement(constraint) == null && Assignable(argument, constraint, 0, frameworkMetadata: true);
    }

    internal static partial class ManagedBcl
    {
        internal static void ValidateConstraints(ManagedVm vm, IList<GenericParameter> parameters,
            TypeReference[] types, GenericContext bindings)
        {
            for (int i = 0; i < types.Length; i++)
            {
                var parameter = parameters[i];
                var argument = types[i];
                if ((parameter.HasReferenceTypeConstraint && !HasReferenceConstraint(vm, argument))
                    || (parameter.HasNotNullableValueTypeConstraint && !IsNonNullableValue(vm, argument))
                    || (parameter.HasDefaultConstructorConstraint && !HasPublicConstructor(vm, argument))
                    || parameter.Constraints.Any(c => !SatisfiesTypeConstraint(vm, argument,
                        vm.ResolveType(c.ConstraintType, bindings))))
                {
                    throw new ArgumentException($"'{argument.FullName}' does not satisfy the constraints of '{parameter.Name}'.");
                }
            }
        }

        private static bool IsNonNullableValue(ManagedVm vm, TypeReference type) => type is GenericParameter p
            ? p.HasNotNullableValueTypeConstraint
            : (type.IsValueType || vm.FindGuestType(type)?.IsValueType == true) && ManagedVm.NullableElement(type) == null;

        private static bool HasPublicConstructor(ManagedVm vm, TypeReference type)
        {
            if (type is GenericParameter p)
            {
                return p.HasDefaultConstructorConstraint || p.HasNotNullableValueTypeConstraint;
            }
            if (type.IsValueType || vm.FindGuestType(type)?.IsValueType == true)
            {
                return true;
            }
            var definition = vm.FindGuestType(type) ?? FrameworkTypeDefinition(type);
            return definition is { IsAbstract: false } && definition.Methods.Any(m =>
                m.IsConstructor && !m.IsStatic && m.IsPublic && !m.HasParameters);
        }

        private static bool HasReferenceConstraint(ManagedVm vm, TypeReference type)
        {
            if (type is not GenericParameter parameter)
            {
                return !type.IsValueType && vm.FindGuestType(type)?.IsValueType != true;
            }
            if (parameter.HasReferenceTypeConstraint)
            {
                return true;
            }
            // An interface constraint alone also admits value types. A class bound can establish
            // reference semantics without the ReferenceTypeConstraint metadata bit.
            return parameter.Constraints.Any(c => IsReferenceClass(vm, c.ConstraintType));
        }

        private static bool IsReferenceClass(ManagedVm vm, TypeReference type)
        {
            if (type is GenericParameter || type.IsValueType || type.FullName is "System.Object" or "System.ValueType" or "System.Enum")
            {
                return false;
            }
            return (vm.FindGuestType(type) ?? FrameworkTypeDefinition(type)) is { IsInterface: false, IsValueType: false };
        }

        private static bool SatisfiesTypeConstraint(ManagedVm vm, TypeReference source, TypeReference expected)
        {
            var target = ReflectionKey(expected);
            var queue = new Queue<TypeReference>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            queue.Enqueue(source);
            while (queue.TryDequeue(out var candidate))
            {
                vm.Tick();
                var key = ReflectionKey(candidate);
                if (key == target)
                {
                    return true;
                }
                if (!visited.Add(key))
                {
                    continue;
                }
                if (visited.Count > 256)
                {
                    throw new VmFaultException("Invalid generic constraint hierarchy.");
                }
                if (expected.MetadataType == MetadataType.Object || (FrameworkValueType(expected)
                    && IsNonNullableValue(vm, candidate)))
                {
                    return true;
                }
                if (candidate is GenericParameter parameter)
                {
                    foreach (var constraint in parameter.Constraints)
                    {
                        queue.Enqueue(constraint.ConstraintType);
                    }
                    continue;
                }
                if (!IsOpen(vm, candidate) && !IsOpen(vm, expected))
                {
                    if (vm.IsClosedConstraintAssignable(candidate, expected))
                    {
                        return true;
                    }
                    continue;
                }
                if ((vm.FindGuestType(candidate) ?? FrameworkTypeDefinition(candidate)) is not { } metadata)
                {
                    continue;
                }
                var bindings = GenericContext.For(candidate);
                if (metadata.BaseType != null)
                {
                    queue.Enqueue(vm.ResolveType(metadata.BaseType, bindings));
                }
                foreach (var contract in metadata.Interfaces)
                {
                    queue.Enqueue(vm.ResolveType(contract.InterfaceType, bindings));
                }
            }
            return false;
        }

        private static bool FrameworkValueType(TypeReference type) => type.FullName == "System.ValueType"
            && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type));
    }
}
