using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool ModuleIsCollectible(ModuleDefinition module) => PackageAssemblies.CustomScope(module) is { } scope &&
            StreamContexts.TryGetValue(scope, out var context) && context.Collectible;

        private static bool TryMemberCollectibility(ManagedVm vm, object? member, out bool collectible)
        {
            collectible = member switch
            {
                BclType type => TypeIsCollectible(vm, type.Metadata),
                BclMethod method => TypeIsCollectible(vm, method.ReflectedType) || TypeIsCollectible(vm, method.DeclaringType) ||
                    method.MethodArguments?.Any(type => TypeIsCollectible(vm, type)) == true,
                BclField field => TypeIsCollectible(vm, field.ReflectedType),
                BclProperty property => TypeIsCollectible(vm, property.ReflectedType),
                GuestEvent @event => TypeIsCollectible(vm, @event.Reflected),
                MappedMethod method => TypeIsCollectible(vm, method.Reflected),
                BoundProperty property => TypeIsCollectible(vm, property.Getter.Reflected),
                StringOperator => false,
                _ => false
            };
            return member is BclType or BclMethod or BclField or BclProperty or GuestEvent or MappedMethod or BoundProperty or StringOperator;
        }

        private static bool TypeIsCollectible(ManagedVm vm, TypeReference type, int depth = 0)
        {
            if (depth >= 64) throw new VmLimitException("Type collectibility exceeds the mod type depth limit.");
            vm.Tick();
            return type switch
            {
                GenericParameter { Owner: MethodReference method } => TypeIsCollectible(vm, method.DeclaringType, depth + 1),
                GenericParameter { Owner: TypeReference owner } => TypeIsCollectible(vm, owner, depth + 1),
                GenericInstanceType generic => TypeIsCollectible(vm, generic.ElementType, depth + 1) ||
                    generic.GenericArguments.Any(argument => TypeIsCollectible(vm, argument, depth + 1)),
                FunctionPointerType pointer => TypeIsCollectible(vm, pointer.ReturnType, depth + 1) ||
                    pointer.Parameters.Any(parameter => TypeIsCollectible(vm, parameter.ParameterType, depth + 1)),
                TypeSpecification specification => TypeIsCollectible(vm, specification.ElementType, depth + 1),
                _ => vm.FindGuestType(type) is { } definition && ModuleIsCollectible(definition.Module)
            };
        }
    }
}
