using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private bool TryUnsafeAccessor(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        if (method.HasBody && method.Body.Instructions.Count != 0) return false;
        var attribute = method.CustomAttributes.SingleOrDefault(a =>
            a.AttributeType.FullName == "System.Runtime.CompilerServices.UnsafeAccessorAttribute" &&
            Vm.FindGuestType(a.AttributeType) is { } definition && Vm.Assemblies.IsFrameworkImage(definition.Module));
        if (attribute == null) return false;
        if (!method.IsStatic || method.HasGenericParameters || method.Parameters.Count == 0 ||
            attribute.ConstructorArguments is not [{ Value: int kind }] || kind is not (1 or 2))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "unsafe accessor signature");

        var receiverType = Vm.ResolveType(method.Parameters[0].ParameterType, GenericContext.Empty);
        var owner = Vm.FindGuestType(receiverType);
        if (owner == null || !Vm.Assemblies.IsFrameworkImage(owner.Module))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "unsafe accessor target outside verified framework images");
        var alias = attribute.Properties.FirstOrDefault(p => p.Name == "Name").Argument.Value as string ?? method.Name;
        string Identity(TypeReference type) => ManagedVm.TypeKey(Vm.ResolveType(type, GenericContext.Empty));
        var signature = method.Parameters.Skip(1).Select(p => Identity(p.ParameterType)).ToArray();
        var target = owner.Methods.SingleOrDefault(m => m.Name == alias && m.IsStatic == (kind == 2) &&
            !m.HasGenericParameters && m.Parameters.Count == signature.Length &&
            Identity(m.ReturnType) == Identity(method.ReturnType) &&
            m.Parameters.Select(p => Identity(p.ParameterType)).SequenceEqual(signature));
        if (target == null) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"unsafe accessor target '{owner.FullName}::{alias}'");
        result = Vm.Call(target, GenericContext.Empty, kind == 2 ? null : args[0], args[1..], reflectedDefinition: target);
        return true;
    }
}
