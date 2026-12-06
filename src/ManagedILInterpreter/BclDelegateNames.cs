using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryCreateNamedDelegate(ManagedVm vm, MethodReference site, object?[] args, out object? result)
        {
            result = null;
            bool isStatic = site.Parameters[1].ParameterType.FullName == "System.Type";
            if ((!isStatic && site.Parameters[1].ParameterType.MetadataType != MetadataType.Object) ||
                args.Length is < 3 or > 5 || site.ReturnType.FullName != "System.Delegate" ||
                !ValidScalarSignature(site) || site.Parameters.Skip(3).Any(p => p.ParameterType.MetadataType != MetadataType.Boolean))
            {
                return false;
            }

            ArgumentNullException.ThrowIfNull(args[0], "type");
            ArgumentNullException.ThrowIfNull(args[1], "target");
            ArgumentNullException.ThrowIfNull(args[2], "method");

            if (args[0] is not BclType delegateType)
            {
                throw new ArgumentException("The supplied type must be a runtime type.", "type");
            }

            var owner = isStatic ? (args[1] as BclType)?.Metadata
                ?? throw new ArgumentException("The target must be a runtime type.", "target")
                : RuntimeTypeOf(vm, site.Module, args[1]);
            if (isStatic && IsOpen(vm, owner!))
            {
                throw new ArgumentException("The target must be a closed type.", "target");
            }

            var type = delegateType.Metadata;
            var signature = DelegateShape(vm, type, allowOpen: true)
                ?? throw new ArgumentException("The supplied type must be a delegate.", "type");
            var name = (string)args[2]!;
            int terminator = name.IndexOf('\0');
            if (terminator >= 0)
            {
                // CoreCLR passes the name to its native search as a NUL-terminated string.
                name = name[..terminator];
            }

            if (owner != null)
            {
                var comparison = args.Length >= 4 && (bool)args[3]! ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var (definition, declaring) in vm.NamedDelegateMethods(owner, name, comparison, isStatic, signature.Parameters.Length))
                {
                    var entry = BindDelegate(vm, new BclMethod(definition, declaring, declaring), signature.Return,
                        signature.Parameters, isStatic ? null : args[1], allowBound: !isStatic, exactSignature: true);
                    if (entry != null)
                    {
                        result = new BclDelegate(type, entry);
                        return true;
                    }
                }
            }

            if (args.Length < 5 || (bool)args[4]!)
            {
                throw new ArgumentException($"Cannot bind '{name}' to '{type.FullName}'.");
            }

            return true;
        }

        private static bool NamedDelegateTypeMatches(ManagedVm vm, TypeReference from, TypeReference to)
        {
            if (Matches(from, to))
            {
                return true;
            }

            var fromStorage = vm.DelegateEnumStorage(from);
            var toStorage = vm.DelegateEnumStorage(to);
            return (fromStorage != null || toStorage != null) && Matches(fromStorage ?? from, toStorage ?? to);
        }
    }

    internal partial class ManagedVm
    {
        internal TypeReference? DelegateEnumStorage(TypeReference type) => FindGuestType(type) is { IsEnum: true } definition
            ? EnumStorage(definition) : ManagedBcl.IsBoundEnumType(type) ? type.Module.TypeSystem.Int32 : null;

        internal (MethodDefinition Method, TypeReference Type) ResolveClosedDelegateMethod(MethodDefinition method,
            TypeReference owner, TypeReference runtime) => ResolveVirtualMethod(method, owner, runtime, (method, owner)) ?? (method, owner);

        internal IEnumerable<(MethodDefinition Method, TypeReference Type)> NamedDelegateMethods(TypeReference owner,
            string name, StringComparison comparison, bool isStatic, int arity)
        {
            var hierarchy = Ancestors(owner).ToArray();
            for (int depth = 0; depth < hierarchy.Length; depth++)
            {
                var (type, definition) = hierarchy[depth];
                // The runtime tests the most recently declared nonvirtual method first. At the
                // original type it then visits the effective vtable before continuing to its base.
                for (int i = definition.Methods.Count - 1; i >= 0; i--)
                {
                    Tick();
                    var method = definition.Methods[i];
                    if (method.IsStatic == isStatic && (!method.IsVirtual || definition.IsInterface) && Accept(method))
                    {
                        yield return (method, type);
                    }
                }

                if (depth == 0 && !isStatic)
                {
                    foreach (var (slotType, slotOwner) in hierarchy)
                    {
                        if (slotOwner.IsInterface)
                        {
                            continue;
                        }

                        for (int i = slotOwner.Methods.Count - 1; i >= 0; i--)
                        {
                            Tick();
                            var slot = slotOwner.Methods[i];
                            if (slot.IsVirtual && slot.IsNewSlot && slot.Parameters.Count == arity && !slot.HasGenericParameters)
                            {
                                var implementation = ResolveClosedDelegateMethod(slot, slotType, owner);
                                if (Accept(implementation.Method))
                                {
                                    yield return implementation;
                                }
                            }
                        }
                    }
                }
            }

            bool Accept(MethodDefinition method) => method.Parameters.Count == arity && !method.HasGenericParameters &&
                method.Name.Equals(name, comparison) && !IsVarArg(method);
        }
    }
}
