using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly Dictionary<(MethodDefinition Slot, TypeDefinition Owner, TypeDefinition Receiver),
            (MethodDefinition Method, TypeReference Type)?> frameworkClassDispatch = new();

        internal (MethodDefinition Method, TypeReference Type, TypeReference[]? Arguments) DescribePointer(
            VmFunction pointer, object? target, MethodDefinition? definition)
        {
            var site = pointer.Method;
            var owner = ResolveType(site.DeclaringType, pointer.Generics);
            var bindings = Bind(site, pointer.Generics, owner);
            var exact = definition == null ? FindMethod(site, owner) : (Method: definition, Type: owner);
            if (pointer.Virtual && target is GuestObject guest)
            {
                exact = ResolveVirtualMethod(site, owner, guest.Type, exact);
            }

            if (exact is not { } body || PackageAssemblies.IsFramework(PackageAssemblies.Scope(body.Type)) &&
                FindGuestType(body.Type) != body.Method.DeclaringType &&
                ManagedBcl.FrameworkTypeDefinition(body.Type) != body.Method.DeclaringType)
            {
                throw new VmFaultException($"Method metadata is unavailable for delegate target '{site.FullName}'.");
            }

            return (body.Method, body.Type, body.Method.HasGenericParameters ? bindings.Methods.ToArray() : null);
        }

        internal (MethodDefinition Method, TypeReference Type)? ResolveFunctionOverride(
            MethodReference site, TypeReference owner, object receiver)
        {
            var exact = FindMethod(site, owner);
            return receiver is GuestObject guest ? ResolveVirtualMethod(site, owner, guest.Type, exact) : exact;
        }

        internal (MethodDefinition Method, TypeReference Type, TypeReference[]? Arguments)? FrameworkDelegateTarget(
            VmFunction pointer, object? target, MethodDefinition? definition, bool resolveVirtual)
        {
            var site = pointer.Method;
            var owner = ResolveType(site.DeclaringType, pointer.Generics);
            if (ManagedBcl.FrameworkTypeDefinition(owner) is not { } catalog || FindGuestType(owner) != null)
            {
                return null;
            }
            definition ??= catalog.Methods.FirstOrDefault(candidate => candidate.Name == site.Name &&
                MatchesSignature(site, GenericContext.Empty, candidate, GenericContext.Empty));
            if (definition == null || definition.DeclaringType != catalog)
            {
                return null;
            }

            var body = (Method: definition, Type: owner);
            if (resolveVirtual && site.HasThis && definition.IsVirtual && target != null &&
                ManagedBcl.RuntimeTypeOf(this, owner.Module, target) is { } runtime)
            {
                body = (definition.DeclaringType.IsInterface ? ResolveInterfaceMappingSlot(definition, owner, runtime) :
                    ClassOverride(site, owner, FrameworkMappingReceiver(runtime), body, frameworkMetadata: true)) ?? body;
            }
            var arguments = body.Method.HasGenericParameters ? Bind(site, pointer.Generics, owner).Methods.ToArray() : null;
            return (body.Method, body.Type, arguments);
        }

        private (MethodDefinition Method, TypeReference Type)? ResolveVirtualMethod(MethodReference site, TypeReference owner,
            TypeReference runtime, (MethodDefinition Method, TypeReference Type)? declaration)
        {
            if (declaration?.Method.IsVirtual == false)
            {
                return declaration;
            }

            var name = owner.GetElementType().Name;
            bool frameworkInterface = declaration == null && name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) &&
                PackageAssemblies.IsFramework(PackageAssemblies.Scope(owner));
            if (declaration == null && frameworkInterface && owner.FullName is "System.IUtf8SpanFormattable" or "System.ISpanFormattable")
            {
                declaration = FindMethod(site, owner, frameworkMetadata: true);
            }
            if (declaration?.Method.DeclaringType.IsInterface == true || frameworkInterface)
            {
                return InterfaceDispatch(site, owner, runtime, declaration);
            }

            if (declaration is { Type: TypeDefinition slotOwner } slot && runtime is TypeDefinition receiver &&
                assemblies.IsFrameworkImage(slotOwner.Module) && assemblies.IsFrameworkImage(receiver.Module))
            {
                if (ReferenceEquals(slotOwner, receiver)) return declaration;
                var key = (slot.Method, slotOwner, receiver);
                if (!frameworkClassDispatch.TryGetValue(key, out var implementation))
                {
                    implementation = ClassOverride(site, owner, runtime, declaration);
                    if (frameworkClassDispatch.Count < 4096) frameworkClassDispatch.Add(key, implementation);
                }
                return implementation;
            }

            return ClassOverride(site, owner, runtime, declaration);
        }

        private (MethodDefinition Method, TypeReference Type)? ClassOverride(MethodReference site, TypeReference owner,
            TypeReference runtime, (MethodDefinition Method, TypeReference Type)? slot, bool frameworkMetadata = false)
        {
            if (slot?.Method.IsFinal == true)
            {
                return slot;
            }

            var original = TypeKey(slot?.Type ?? owner);
            var overrides = new Dictionary<string, MethodReference> { [original] = slot?.Method ?? site };
            bool hidden = false;
            foreach (var (type, d) in Ancestors(runtime, frameworkMetadata).TakeWhile(pair => TypeKey(pair.Type) != original).Reverse())
            {
                var context = GenericContext.For(type);
                MethodReference inherited = slot?.Method ?? site;
                var inheritedContext = GenericContext.Empty;
                var candidateContext = GenericContext.Empty;
                if ((slot?.Type ?? owner) is GenericInstanceType inheritedOwner)
                {
                    // Express the base slot in the overriding type's parameters, which
                    // the base may reorder or substitute before the caller closes them.
                    var baseName = TypeKey(inheritedOwner.ElementType);
                    var projected = TypeHierarchy(OpenInstance(d), frameworkMetadata: frameworkMetadata)
                        .FirstOrDefault(t => TypeKey(t.GetElementType()) == baseName);
                    inheritedContext = GenericContext.For(projected ?? inheritedOwner);
                    if (projected == null)
                    {
                        candidateContext = context;
                    }
                }
                foreach (var method in d.Methods)
                {
                    if (method.IsStatic || !method.IsVirtual)
                    {
                        continue;
                    }

                    bool explicitOverride = false;
                    if (method.HasOverrides)
                    {
                        foreach (var implementation in method.Overrides)
                        {
                            if (overrides.TryGetValue(TypeKey(ResolveType(implementation.DeclaringType, context)), out var declared) &&
                                implementation.Name == declared.Name &&
                                MatchesSignature(implementation, GenericContext.Empty, declared, GenericContext.Empty))
                            {
                                explicitOverride = true;
                                break;
                            }
                        }
                    }
                    if (!explicitOverride && (hidden || method.Name != inherited.Name ||
                        !MatchesSignature(inherited, inheritedContext, method, candidateContext)))
                    {
                        continue;
                    }

                    if (!explicitOverride && method.IsNewSlot)
                    {
                        hidden = true;
                        continue;
                    }
                    slot = (method, type);
                    overrides[TypeKey(type)] = method;
                    if (method.IsFinal)
                    {
                        return slot;
                    }
                }
            }
            return slot;
        }

        internal (MethodDefinition Method, TypeReference Type) StaticInterfaceTarget(MethodReference site, TypeReference owner, TypeReference runtime)
        {
            var key = (site, TypeKey(owner), TypeKey(runtime));
            var targets = staticInterfaceTargets.ForScope(PackageAssemblies.CacheScope(runtime) ??
                PackageAssemblies.CacheScope(owner) ?? PackageAssemblies.CustomScope(site.Module));
            if (targets.TryGetValue(key, out var target)) return target;
            (MethodDefinition Method, TypeReference Type)? declaration = null;
            var guest = FindGuestType(owner);
            if ((guest ?? ManagedBcl.FrameworkInterfaceDefinition(owner)) is { } definition)
            {
                var slot = definition.IsInterface ? definition.Methods.FirstOrDefault(m =>
                    m.IsStatic && m.IsVirtual && m.Name == site.Name && MatchesSignature(m, GenericContext.Empty, site, GenericContext.Empty)) : null;
                if (slot != null)
                {
                    declaration = (slot, owner);
                }
                else
                {
                    throw new VmFaultException($"Invalid constrained static interface slot '{site.FullName}'.");
                }
            }
            target = InterfaceDispatch(site, owner, runtime, declaration)
                ?? throw new EntryPointNotFoundException($"Missing static interface implementation of '{site.FullName}'.");
            if (targets.Count < 4096) targets.Add(key, target);
            return target;
        }

        private readonly AssemblyTypeCache<(MethodReference Site, string Owner, string Runtime),
            (MethodDefinition Method, TypeReference Type)> staticInterfaceTargets = new();

        internal bool ImplementsMappedInterface(TypeReference runtime, TypeReference contract) =>
            HasGenericArrayInterfaceMap(runtime, contract) || ReflectedInterfaces(FrameworkMappingReceiver(runtime))
                .Any(type => AssignabilityKey(type) == AssignabilityKey(contract) || Variant(type, contract, 0, frameworkMetadata: true));

        internal (MethodDefinition Method, TypeReference Type)? ResolveInterfaceMappingSlot(MethodDefinition slot, TypeReference owner,
            TypeReference runtime)
        {
            runtime = FrameworkMappingReceiver(runtime);
            if (runtime is not GenericInstanceType && HierarchyDefinition(runtime, true) is { HasGenericParameters: true } definition)
            {
                runtime = OpenInstance(definition);
            }

            return InterfaceDispatch(slot, owner, runtime, (slot, owner), forReflection: true);
        }

        private (MethodDefinition Method, TypeReference Type)? InterfaceDispatch(MethodReference site, TypeReference owner,
            TypeReference runtime, (MethodDefinition Method, TypeReference Type)? declaration, bool forReflection = false)
        {
            var requested = TypeKey(owner);
            var interfaces = new List<TypeReference>();
            var included = new HashSet<string>();
            bool frameworkMetadata = forReflection || declaration is { } member &&
                PackageAssemblies.IsFramework(PackageAssemblies.Scope(member.Type));
            var introduced = new List<(TypeReference Class, TypeDefinition Definition, TypeReference Contract, TypeReference OpenContract)>();
            foreach (var (type, definition) in Ancestors(runtime, frameworkMetadata))
            {
                var level = new HashSet<string>();
                var context = GenericContext.For(type);
                if (!site.HasThis && definition.IsInterface && included.Add(TypeKey(type)))
                {
                    interfaces.Add(type);
                    if (TypeKey(type) == requested)
                    {
                        introduced.Add((type, definition, type, OpenInstance(definition)));
                    }
                }
                foreach (var impl in definition.Interfaces)
                {
                    var direct = ResolveType(impl.InterfaceType, GenericContext.Empty);
                    foreach (var openContract in TypeHierarchy(direct, frameworkMetadata: frameworkMetadata))
                    {
                        var contract = ResolveType(openContract, context);
                        var identity = TypeKey(contract);
                        if (included.Add(identity))
                        {
                            interfaces.Add(contract);
                        }

                        if (level.Add(identity) && (identity == requested || Variant(contract, owner, 0, frameworkMetadata)))
                        {
                            introduced.Add((type, definition, contract, openContract));
                        }
                    }
                }
            }
            // CoreCLR searches from derived class to base class. An exact interface wins
            // over variant instantiations on that class, not over implementations on a derived class.
            var slots = introduced.GroupBy(p => TypeKey(p.Class))
                .SelectMany(level => level.OrderByDescending(p => TypeKey(p.Contract) == requested)).ToArray();
            foreach (var (implementer, implementerDefinition, contract, openContract) in slots)
            {
                // Binding-created MethodReferences can already contain closed types.
                bool synthetic = declaration == null && site.MetadataToken.RID == 0;
                var slot = declaration?.Method ?? (synthetic ? ProjectInterfaceSlot(site, owner, contract) : site);
                var contractContext = GenericContext.For(synthetic ? contract : openContract);
                var implementerContext = GenericContext.For(implementer);
                foreach (var (openType, definition) in Ancestors(OpenInstance(implementerDefinition), frameworkMetadata))
                {
                    var type = ResolveType(openType, implementerContext);
                    var context = GenericContext.For(type);
                    if (!site.HasThis && definition.IsInterface)
                    {
                        continue;
                    }

                    var method = definition.Methods.FirstOrDefault(m => m.HasThis == site.HasThis && OverridesSlot(m, context, slot, contract, synthetic));
                    if (method == null && site.HasThis)
                    {
                        var candidateContext = GenericContext.For(synthetic ? type : openType);
                        method = definition.Methods.FirstOrDefault(m => !m.IsStatic && m.IsPublic && m.Name == slot.Name &&
                            MatchesSignature(slot, contractContext, m, candidateContext));
                    }

                    if (method != null)
                    {
                        return !method.IsStatic && method.IsVirtual ? ClassOverride(method, type, runtime, (method, type), frameworkMetadata) : (method, type);
                    }
                }
            }
            if (declaration is null)
            {
                return null;
            }

            var defaults = new List<(MethodDefinition Method, TypeReference Type)>();
            foreach (var contract in slots.Take(1).Select(p => p.Contract))
            {
                var slot = declaration.Value.Method;
                defaults.Add((slot, contract));
                foreach (var derived in interfaces)
                {
                    if (HierarchyDefinition(derived, frameworkMetadata) is not { IsInterface: true } d)
                    {
                        continue;
                    }

                    var context = GenericContext.For(derived);
                    foreach (var m in d.Methods)
                    {
                        if (OverridesSlot(m, context, slot, contract))
                        {
                            defaults.Add((m, derived));
                        }
                    }
                }
            }
            var candidates = defaults.DistinctBy(x => (x.Method, TypeKey(x.Type))).ToArray();
            var maximal = candidates.Where(a => !candidates.Any(b => TypeKey(a.Type) != TypeKey(b.Type) &&
                TypeHierarchy(b.Type, frameworkMetadata: frameworkMetadata).Any(t => TypeKey(t) == TypeKey(a.Type)))).ToArray();
            if (maximal.Length == 1 && !maximal[0].Method.IsAbstract)
            {
                return maximal[0];
            }

            if (forReflection)
            {
                return null;
            }

            if (maximal.Length > 1)
            {
                throw new System.Runtime.AmbiguousImplementationException($"Ambiguous interface implementation of '{site.FullName}'.");
            }

            throw new EntryPointNotFoundException($"Missing interface implementation of '{site.FullName}' on '{runtime.FullName}'.");
        }

        // Calls constructed by a static BCL binding may already have a closed parameter
        // (for example IComparable<Cat>.CompareTo(Cat)). Recover the implementing slot's
        // parameter when it is served by a variant contract such as IComparable<Animal>.
        private static MethodReference ProjectInterfaceSlot(MethodReference site, TypeReference owner, TypeReference contract)
        {
            if (owner is not GenericInstanceType { GenericArguments.Count: 1 } requested ||
                contract is not GenericInstanceType { GenericArguments.Count: 1 } implemented ||
                TypeKey(owner) == TypeKey(contract) || site.HasGenericParameters || site is GenericInstanceMethod)
            {
                return site;
            }

            TypeReference Project(TypeReference type)
            {
                if (TypeKey(type) == TypeKey(requested.GenericArguments[0]))
                {
                    return implemented.GenericArguments[0];
                }

                if (type is not GenericInstanceType generic)
                {
                    return type;
                }

                var instance = new GenericInstanceType(generic.ElementType);
                foreach (var a in generic.GenericArguments)
                {
                    instance.GenericArguments.Add(Project(a));
                }

                return instance;
            }
            var projected = new MethodReference(site.Name, Project(site.ReturnType), contract) { HasThis = site.HasThis };
            foreach (var p in site.Parameters)
            {
                projected.Parameters.Add(new ParameterDefinition(Project(p.ParameterType)));
            }

            return projected;
        }

        private bool OverridesSlot(MethodDefinition candidate, GenericContext context, MethodReference site,
            TypeReference contract, bool synthetic = false)
        {
            var signatureContext = synthetic ? GenericContext.For(contract) : GenericContext.Empty;
            foreach (var method in candidate.Overrides)
            {
                // A MethodImpl's declaration identifies the slot, including when the body has a covariant return.
                if (method.Name == site.Name && TypeKey(ResolveType(method.DeclaringType, context)) == TypeKey(contract) &&
                    MatchesSignature(method, signatureContext, site, signatureContext))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
