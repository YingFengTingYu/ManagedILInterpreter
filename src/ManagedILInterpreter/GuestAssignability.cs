using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly Dictionary<(string Actual, string Expected, bool FrameworkMetadata), bool> assignability = [];

        internal bool IsGuestAssignable(TypeReference actual, TypeReference expected, bool frameworkMetadata = false)
        {
            frameworkMetadata |= ManagedBcl.IsNumericInterface(expected);
            if (actual.ContainsGenericParameter || expected.ContainsGenericParameter)
            {
                return Assignable(actual, expected, 0, frameworkMetadata);
            }

            var key = (Actual: TypeKey(actual), Expected: TypeKey(expected), FrameworkMetadata: frameworkMetadata);
            if (key.Actual == key.Expected)
            {
                return true;
            }

            if (assignability.TryGetValue(key, out var known))
            {
                return known;
            }

            bool result = Assignable(actual, expected, 0, frameworkMetadata);
            if (assignability.Count < 4096)
            {
                assignability.Add(key, result);
            }

            return result;
        }

        private static string AssignabilityKey(TypeReference type) =>
            type.ContainsGenericParameter ? ManagedBcl.ReflectionKey(type) : TypeKey(type);

        private bool Assignable(TypeReference actual, TypeReference expected, int depth, bool frameworkMetadata = false)
        {
            if (depth > 64)
            {
                throw new VmFaultException("Mod type conversion is nested too deeply.");
            }

            if (AssignabilityKey(actual) == AssignabilityKey(expected))
            {
                return true;
            }

            if (actual is ByReferenceType or PointerType or FunctionPointerType || expected is ByReferenceType or PointerType or FunctionPointerType ||
                            actual.MetadataType == MetadataType.Void || expected.MetadataType == MetadataType.Void)
            {
                return false;
            }

            if (expected.MetadataType == MetadataType.Object)
            {
                return true;
            }

            if (NullableElement(expected) is { } item && AssignabilityKey(actual) == AssignabilityKey(item))
            {
                return true;
            }

            foreach (var candidate in TypeHierarchy(actual, frameworkMetadata: frameworkMetadata))
            {
                if (AssignabilityKey(candidate) == AssignabilityKey(expected) || Variant(candidate, expected, depth, frameworkMetadata))
                {
                    return true;
                }

                if (candidate is ArrayType array)
                {
                    if (expected is ArrayType shape && array.Rank == shape.Rank && array.IsVector == shape.IsVector &&
                        ArrayElementCompatible(array.ElementType, shape.ElementType, frameworkMetadata))
                    {
                        return true;
                    }
                    // SZ arrays also implement the *invariant* IList<T>/ICollection<T> through the CLR array adapter.
                    if (array.IsVector && expected is GenericInstanceType { GenericArguments.Count: 1 } contract &&
                        IsArrayAdapterContract(contract) &&
                        ArrayElementCompatible(array.ElementType, contract.GenericArguments[0], frameworkMetadata))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private bool Variant(TypeReference actual, TypeReference expected, int depth, bool frameworkMetadata = false)
        {
            if (actual is not GenericInstanceType source || expected is not GenericInstanceType target ||
                TypeKey(source.ElementType) != TypeKey(target.ElementType) ||
                source.GenericArguments.Count != target.GenericArguments.Count)
            {
                return false;
            }

            var definition = HierarchyDefinition(source, frameworkMetadata);
            if (definition != null && (!definition.IsInterface && definition.BaseType?.FullName != "System.MulticastDelegate" ||
                definition.GenericParameters.Count != source.GenericArguments.Count))
            {
                return false;
            }

            for (int i = 0; i < source.GenericArguments.Count; i++)
            {
                var a = source.GenericArguments[i];
                var b = target.GenericArguments[i];
                if (AssignabilityKey(a) == AssignabilityKey(b))
                {
                    continue;
                }

                if (!VarianceReference(a, frameworkMetadata) || !VarianceReference(b, frameworkMetadata))
                {
                    return false;
                }

                var variance = definition is null ? FrameworkVariance(source, i) :
                                    definition.GenericParameters[i].Attributes & GenericParameterAttributes.VarianceMask;
                if (!(variance switch
                {
                    GenericParameterAttributes.Covariant => Assignable(a, b, depth + 1, frameworkMetadata),
                    GenericParameterAttributes.Contravariant => Assignable(b, a, depth + 1, frameworkMetadata),
                    _ => false
                }))
                {
                    return false;
                }
            }
            return true;
        }

        private bool VarianceReference(TypeReference type, bool frameworkMetadata = false) => type switch
        {
            ArrayType => true,
            ByReferenceType or PointerType or FunctionPointerType => false,
            GenericParameter p => p.HasReferenceTypeConstraint || !p.HasNotNullableValueTypeConstraint && p.Constraints.Any(c =>
                HierarchyDefinition(c.ConstraintType, frameworkMetadata) is { IsInterface: false, IsValueType: false } bound &&
                !(PackageAssemblies.IsFramework(PackageAssemblies.Scope(bound)) && bound.FullName is "System.Enum" or "System.ValueType" or "System.Object")),
            _ => !type.IsValueType && HierarchyDefinition(type, frameworkMetadata)?.IsValueType != true
        };

        internal IEnumerable<TypeReference> ReflectedInterfaces(TypeReference root) =>
            root is PointerType or ByReferenceType or FunctionPointerType ? [] : TypeHierarchy(root, interfacesOnly: true, frameworkMetadata: true);

        private IEnumerable<TypeReference> TypeHierarchy(TypeReference root, bool interfacesOnly = false, bool frameworkMetadata = false)
        {
            var pending = new LinkedList<(TypeReference Type, bool Interface)>();
            var seen = new HashSet<string>();
            pending.AddLast((root, false));
            while (pending.First is { } head)
            {
                var current = head.Value;
                pending.RemoveFirst();
                var type = current.Type;
                if (!seen.Add(AssignabilityKey(type)))
                {
                    continue;
                }

                if (seen.Count > 256)
                {
                    throw new VmFaultException("Mod type hierarchy is too large.");
                }

                if (interfacesOnly)
                {
                    Tick();
                }

                if (!interfacesOnly || current.Interface)
                {
                    yield return type;
                }

                // The reflected interface map expands the base class and then each interface in metadata order.
                var next = pending.First;
                foreach (var parent in Parents(type))
                {
                    if (interfacesOnly && next != null) pending.AddBefore(next, parent);
                    else pending.AddLast(parent);
                }
            }

            IEnumerable<(TypeReference Type, bool Interface)> Parents(TypeReference type)
            {
                if (type is GenericParameter parameter)
                {
                    foreach (var constraint in parameter.Constraints)
                    {
                        var target = constraint.ConstraintType;
                        bool isInterface = interfacesOnly && (HierarchyDefinition(target, frameworkMetadata)?.IsInterface ??
                            (PackageAssemblies.IsFramework(PackageAssemblies.Scope(target)) && KnownInterfaceName(target.GetElementType().FullName)));
                        yield return (target, isInterface);
                    }
                }
                else if (HierarchyDefinition(type, frameworkMetadata) is { } definition)
                {
                    var g = GenericContext.For(type);
                    if (definition.BaseType is { } parent)
                    {
                        yield return (ResolveType(parent, g), false);
                    }

                    foreach (var implemented in definition.Interfaces)
                    {
                        yield return (ResolveType(implemented.InterfaceType, g), true);
                    }
                }
                else
                {
                    if (interfacesOnly && type is not TypeSpecification && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) &&
                        ScalarInterfaces(type) is { } interfaces)
                    {
                        foreach (var contract in interfaces)
                        {
                            yield return (contract, true);
                        }

                        yield break;
                    }
                    foreach (var parent in FrameworkParents(type))
                    {
                        yield return (parent, interfacesOnly && !FrameworkClassParent(parent));
                    }
                }
            }
        }
    }
}
