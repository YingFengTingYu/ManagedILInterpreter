using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private readonly record struct MetadataDefinitionKey(ModuleDefinition Module, MetadataToken Token, bool Constructor = false);
        private enum MemberHiding { None, Declared, Inherited }

        private static bool TryMetadataDefinition(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (args.Length != 1 || !site.HasThis || site.Name is not ("HasSameMetadataDefinitionAs" or "GetMemberWithSameMetadataDefinitionAs") ||
                !ValidScalarSignature(site))
            {
                return false;
            }

            if (site.FullName == "System.Boolean System.Reflection.MemberInfo::HasSameMetadataDefinitionAs(System.Reflection.MemberInfo)")
            {
                if (target is GuestObject)
                {
                    // An override in package IL has already been considered by virtual dispatch.
                    throw new NotImplementedException();
                }
                ArgumentNullException.ThrowIfNull(args[0], "other");
                result = MemberDefinitionKey(vm, site.Module, target) is { } key &&
                    MemberDefinitionKey(vm, site.Module, args[0]) == key;
                return true;
            }
            if (site.FullName != "System.Reflection.MemberInfo System.Type::GetMemberWithSameMetadataDefinitionAs(System.Reflection.MemberInfo)" ||
                target is not BclType reflected)
            {
                return false;
            }

            var member = args[0] ?? throw new ArgumentNullException("member");
            var definition = MemberDeclaration(vm, member);
            result = definition != null ? ProjectDefinition(vm, reflected.Metadata, member, definition) :
                member is MappedMethod { Site.DeclaringType: ArrayType } synthetic && reflected.Metadata is ArrayType array
                    ? ProjectArrayMember(vm, site, array, synthetic) : null;
            if (result == null)
            {
                var name = definition?.Name ?? member switch
                {
                    MappedMethod mapped => mapped.Site.Name,
                    BclType type => type.Metadata.Name,
                    GuestObject => (string?)vm.Call(new MethodReference("get_Name", site.Module.TypeSystem.String, site.ReturnType)
                        { HasThis = true }, GenericContext.Empty, member, [], virtualCall: true),
                    _ => null
                };
                throw new ArgumentException(name == null ? "A matching member could not be found." :
                    $"A MemberInfo that matches '{name}' could not be found.", "member");
            }
            return true;
        }

        private static TypeDefinition? TypeDeclaration(ManagedVm vm, TypeReference type)
        {
            type = type is GenericInstanceType generic ? generic.ElementType : type;
            return type switch
            {
                TypeDefinition definition => definition,
                TypeSpecification or GenericParameter => null,
                _ => vm.FindGuestType(type) ?? FrameworkTypeDefinition(vm.Assemblies.Canonical(type))
            };
        }

        private static MethodDefinition? MappedDeclaration(ManagedVm vm, MappedMethod mapped)
        {
            var site = mapped.Site;
            if (FrameworkTypeDefinition(site.DeclaringType) is not { } definition)
            {
                return null;
            }
            foreach (var method in definition.Methods)
            {
                vm.Tick();
                if (method.Name == site.Name && vm.MatchesSignature(site, GenericContext.Empty, method, GenericContext.For(site.DeclaringType)))
                {
                    return method;
                }
            }
            return null;
        }

        private static IMemberDefinition? MemberDeclaration(ManagedVm vm, object? member) => member switch
        {
            BclType type => TypeDeclaration(vm, type.Metadata),
            BclMethod method => method.Metadata,
            BclField field => field.Metadata,
            BclProperty property => property.Metadata,
            GuestEvent @event => @event.Definition,
            MappedMethod mapped => MappedDeclaration(vm, mapped),
            BoundProperty property when MappedDeclaration(vm, property.Getter) is { } getter =>
                getter.DeclaringType.Properties.FirstOrDefault(p => p.GetMethod == getter),
            _ => null
        };

        private static MetadataDefinitionKey? MemberDefinitionKey(ManagedVm vm, ModuleDefinition image, object? member)
        {
            if (MemberDeclaration(vm, member) is { MetadataToken.RID: > 0 } definition)
            {
                return new((definition as TypeDefinition ?? definition.DeclaringType).Module, definition.MetadataToken);
            }
            return member switch
            {
                BclType { Metadata: GenericParameter { MetadataToken.RID: > 0 } parameter } =>
                    new(parameter.Module, parameter.MetadataToken),
                BclType { Metadata: ArrayType or ByReferenceType or PointerType or FunctionPointerType } type
                    when ReflectedTypeModule(vm, image, type.Metadata) is { } module =>
                    new(module, new MetadataToken(TokenType.TypeDef, 0)),
                MappedMethod { Site.DeclaringType: ArrayType array } method
                    when ReflectedTypeModule(vm, image, array) is { } module =>
                    new(module, new MetadataToken(TokenType.Method, 0), method.IsConstructor),
                _ => null
            };
        }

        // Element types and array intrinsics use a zero-RID token in the element's runtime module.
        private static ModuleDefinition? ReflectedTypeModule(ManagedVm vm, ModuleDefinition image, TypeReference type) =>
            type.GetElementType() switch
            {
                GenericParameter parameter => parameter.Module,
                FunctionPointerType => FrameworkTypeDefinition(image.TypeSystem.Object)?.Module,
                var element => TypeDeclaration(vm, element)?.Module
            };

        private static object? ProjectArrayMember(ManagedVm vm, MethodReference site, ArrayType type, MappedMethod member)
        {
            var module = ReflectedTypeModule(vm, site.Module, type);
            if (module == null || module != ReflectedTypeModule(vm, site.Module, member.Site.DeclaringType))
            {
                return null;
            }
            if (!member.IsConstructor)
            {
                return arrayMethods.GetValue(type, BuildArrayMethods).FirstOrDefault(m =>
                    m.Site.DeclaringType is ArrayType && m.Site.Name == member.Site.Name);
            }

            var query = new MethodReference("GetConstructors", new ArrayType(site.ReturnType), site.DeclaringType) { HasThis = true };
            return TryMappedMember(vm, query, new BclType(type), [], out var constructors) && constructors is Array { Length: > 0 } found
                ? found.GetValue(0) : null;
        }

        private static object? ProjectDefinition(ManagedVm vm, TypeReference reflected, object member, IMemberDefinition definition)
        {
            var owner = definition.DeclaringType;
            if (owner == null)
            {
                return null;
            }

            // Interfaces contribute their inherited fields to a type's field cache.
            if (definition is FieldDefinition { IsPrivate: false } field && owner.IsInterface)
            {
                foreach (var contract in vm.ReflectedInterfaces(reflected))
                {
                    vm.Tick();
                    if (TypeDeclaration(vm, contract) == owner)
                    {
                        return new BclField(field, contract, reflected);
                    }
                }
            }

            var derived = new List<(TypeReference Type, TypeDefinition? Definition)>();
            for (TypeReference? type = reflected; type != null;)
            {
                vm.Tick();
                if (derived.Count >= 256)
                {
                    throw new VmFaultException("Invalid guest inheritance depth.");
                }
                var candidate = TypeDeclaration(vm, type);
                if (candidate == owner)
                {
                    if (definition is TypeDefinition nested)
                    {
                        return new BclType(nested);
                    }
                    var viewed = InheritedReflectionType(vm, definition, type, derived);
                    return (member, definition) switch
                    {
                        (MappedMethod mapped, MethodDefinition) => mapped with { Reflected = viewed },
                        (BoundProperty property, PropertyDefinition) => new BoundProperty(property.Getter with { Reflected = viewed }),
                        (_, MethodDefinition method) => new BclMethod(method, type, viewed),
                        (_, FieldDefinition foundField) => new BclField(foundField, type, viewed),
                        (_, PropertyDefinition property) => new BclProperty(property, type, viewed),
                        (_, EventDefinition @event) => new GuestEvent(@event, type, viewed),
                        _ => null
                    };
                }
                derived.Add((type, candidate));
                type = DefinitionLookupParent(vm, type, candidate);
            }
            return null;
        }

        private static TypeReference? DefinitionLookupParent(ManagedVm vm, TypeReference type, TypeDefinition? definition)
        {
            if (type is ArrayType)
            {
                return new TypeReference("System", "Array", type.Module, type.Module.TypeSystem.CoreLibrary);
            }
            if (type is GenericParameter parameter)
            {
                foreach (var constraint in parameter.Constraints)
                {
                    vm.Tick();
                    if (TypeDeclaration(vm, constraint.ConstraintType) is { IsInterface: false })
                    {
                        return constraint.ConstraintType;
                    }
                }
                return parameter.HasNotNullableValueTypeConstraint
                    ? new TypeReference("System", "ValueType", type.Module, type.Module.TypeSystem.CoreLibrary)
                    : type.Module.TypeSystem.Object;
            }
            return definition?.BaseType is { } parent ? vm.ResolveType(parent, GenericContext.For(type)) : null;
        }

        private static TypeReference InheritedReflectionType(ManagedVm vm, IMemberDefinition member, TypeReference declaring,
            List<(TypeReference Type, TypeDefinition? Definition)> derived)
        {
            // If a member is absent from the receiver's cache, RuntimeType repeats the lookup on each base type.
            if (member switch
                {
                    MethodDefinition method => method.IsConstructor || method.IsPrivate && !method.IsVirtual,
                    FieldDefinition field => field.IsPrivate,
                    PropertyDefinition property => !HasNonPrivateAccessor(property),
                    EventDefinition @event => !HasNonPrivateAccessor(@event),
                    _ => true
                })
            {
                return declaring;
            }

            var reflected = declaring;
            for (int i = derived.Count - 1; i >= 0; i--)
            {
                var (type, definition) = derived[i];
                var hiding = definition == null ? MemberHiding.None : HidesMetadataMember(vm, member, type, definition);
                if (hiding == MemberHiding.Inherited)
                {
                    break;
                }
                if (hiding == MemberHiding.None)
                {
                    reflected = type;
                }
            }
            return reflected;
        }

        private static MemberHiding HidesMetadataMember(ManagedVm vm, IMemberDefinition member, TypeReference type, TypeDefinition definition)
        {
            bool Overrides(MethodDefinition? candidate, MethodDefinition? original) =>
                candidate is { IsVirtual: true, IsStatic: false } && original is { IsVirtual: true, IsStatic: false, IsFinal: false } &&
                (candidate.Overrides.Any(m => m.Name == original.Name &&
                    TypeDeclaration(vm, m.DeclaringType) == original.DeclaringType &&
                    vm.MatchesSignature(m, GenericContext.Empty, original, GenericContext.Empty)) ||
                 candidate.Name == original.Name && ParentMethod(vm, new BclMethod(candidate, type, type))?.Metadata == original);

            var hiding = MemberHiding.None;
            switch (member)
            {
                case MethodDefinition { IsVirtual: true, IsFinal: false } method:
                    foreach (var candidate in definition.Methods)
                    {
                        vm.Tick();
                        if (candidate.Name == method.Name && Overrides(candidate, method))
                        {
                            return MemberHiding.Inherited;
                        }
                    }
                    break;
                case PropertyDefinition property:
                    foreach (var candidate in definition.Properties)
                    {
                        vm.Tick();
                        if (candidate.Name == property.Name &&
                            (Overrides(candidate.GetMethod ?? candidate.SetMethod, property.GetMethod ?? property.SetMethod) ||
                             candidate.HasThis == property.HasThis && Matches(candidate.PropertyType, property.PropertyType) &&
                             candidate.Parameters.Select(p => p.ParameterType).Select(ManagedVm.TypeKey)
                                 .SequenceEqual(property.Parameters.Select(p => p.ParameterType).Select(ManagedVm.TypeKey))))
                        {
                            if (HasNonPrivateAccessor(candidate))
                            {
                                return MemberHiding.Inherited;
                            }
                            hiding = MemberHiding.Declared;
                        }
                    }
                    break;
                case EventDefinition @event:
                    foreach (var candidate in definition.Events)
                    {
                        vm.Tick();
                        if (candidate.Name == @event.Name)
                        {
                            if (HasNonPrivateAccessor(candidate))
                            {
                                return MemberHiding.Inherited;
                            }
                            hiding = MemberHiding.Declared;
                        }
                    }
                    break;
            }
            return hiding;
        }

        private static bool HasNonPrivateAccessor(PropertyDefinition property) =>
            property.GetMethod?.IsPrivate == false || property.SetMethod?.IsPrivate == false ||
            property.OtherMethods.Any(method => !method.IsPrivate);

        private static bool HasNonPrivateAccessor(EventDefinition @event) =>
            @event.AddMethod?.IsPrivate == false || @event.RemoveMethod?.IsPrivate == false || @event.InvokeMethod?.IsPrivate == false ||
            @event.OtherMethods.Any(method => !method.IsPrivate);
    }
}
