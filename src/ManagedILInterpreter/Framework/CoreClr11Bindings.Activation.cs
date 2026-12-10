using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private enum ActivationOperation { Allocate, ConstructObject, ConstructValue }

    private sealed record Activation(TypeReference Type, ActivationOperation Operation, MethodDefinition? Constructor = null);
    private readonly Dictionary<VmPointer, Activation> activationExports = [];

    private VmPointer ActivationExport(Activation activation)
    {
        var pointer = OpaqueToken();
        activationExports.Add(pointer, activation);
        return pointer;
    }

    private void ProvideUninitializedAllocator(MethodDefinition method, object?[] args)
    {
        var requested = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
        var type = ManagedVm.NullableElement(requested) ?? requested;
        if (type is TypeSpecification and not GenericInstanceType || type.FullName is "System.String" or "System.Void" ||
            type.ContainsGenericParameter || ManagedBcl.IsByRefLike(Vm, type))
            throw new ArgumentException($"Cannot allocate an uninitialized guest '{type.FullName}'.");
        if (Vm.FindGuestType(type) is not { } definition || definition.IsInterface || definition.IsAbstract)
            throw new MemberAccessException($"Cannot instantiate guest '{type.FullName}'.");
        if (Vm.IsGuestAssignable(type, Vm.Assemblies.CoreType("System.Delegate")))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "uninitialized delegate allocation");
        ((VmReference)args[1]!).Value = ActivationExport(new(type, ActivationOperation.Allocate));
        ((VmReference)args[2]!).Value = Handle(type);
    }

    private void ProvideActivation(MethodDefinition method, object?[] args)
    {
        var descriptor = ((VmReference)Field(args[0], "_ptr")!).Value;
        var type = (TypeReference)((VmPointer)Field(descriptor, "m_handle")!).Owner;
        var definition = Vm.FindGuestType(type);
        if (definition == null || !definition.IsClass || definition.IsAbstract ||
            definition.IsInterface || type.ContainsGenericParameter || type is TypeSpecification and not GenericInstanceType)
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"activation for {type}");
        var ctor = definition.Methods.SingleOrDefault(m => !m.IsStatic && m.IsConstructor && !m.HasParameters);
        if (ctor == null && !type.IsValueType) throw new MissingMethodException(type.FullName, ".ctor");
        ((VmReference)args[1]!).Value = ManagedVm.NullableElement(type) == null ? ActivationExport(new(type, ActivationOperation.Allocate)) : null;
        ((VmReference)args[2]!).Value = Handle(type);
        ((VmReference)args[3]!).Value = ctor == null ? null : ActivationExport(new(type, ActivationOperation.ConstructObject, ctor));
        ((VmReference)args[4]!).Value = ctor != null && type.IsValueType ? ActivationExport(new(type, ActivationOperation.ConstructValue, ctor)) : null;
        ((VmReference)args[5]!).Value = Vm.ConvertValue(ctor == null || ctor.IsPublic ? 1 : 0,
            ((PointerType)method.Parameters[5].ParameterType).ElementType, GenericContext.Empty);
    }

    private object? InvokeActivation(MethodDefinition caller, CallSite signature, Activation activation, object?[] arguments)
    {
        if (!Vm.Assemblies.IsFrameworkImage(caller.Module) || signature.HasThis || arguments.Length != 1)
            throw Vm.FrameworkFailure(caller, IlExecutionKind.Denied, "invalid activation call site");
        if (activation.Operation == ActivationOperation.Allocate && signature.ReturnType.MetadataType == MetadataType.Object &&
            signature.Parameters is [{ ParameterType: PointerType { ElementType.MetadataType: MetadataType.Void } }] &&
            Equals(arguments[0], Handle(activation.Type)))
        {
            Vm.Trace(IlExecutionKind.RuntimeBinding, caller, "allocate " + activation.Type.FullName);
            return activation.Type.IsValueType
                ? Vm.Box(Vm.Default(activation.Type, GenericContext.Empty), activation.Type)
                : Vm.AllocateObject(activation.Type, false);
        }
        if (activation.Operation == ActivationOperation.ConstructObject && signature.ReturnType.MetadataType == MetadataType.Void &&
            signature.Parameters is [{ ParameterType.MetadataType: MetadataType.Object }] &&
            arguments[0] is { } instance && ManagedBcl.RuntimeTypeOf(Vm, caller.Module, instance) is { } runtime &&
            ManagedVm.TypeKey(Vm.ResolveType(runtime, GenericContext.Empty)) == ManagedVm.TypeKey(activation.Type))
        {
            var receiver = activation.Type.IsValueType ? Vm.Unbox(instance, activation.Type, GenericContext.Empty) : instance;
            return CallActivationConstructor(activation, receiver);
        }
        if (activation.Operation == ActivationOperation.ConstructValue && signature.ReturnType.MetadataType == MetadataType.Void &&
            signature.Parameters is [{ ParameterType: ByReferenceType { ElementType.MetadataType: MetadataType.Byte } }] &&
            arguments[0] is VmReference address)
        {
            var source = RecoverTypedReference(address);
            var receiver = source.ElementType is { } sourceType && ManagedVm.TypeKey(sourceType) == ManagedVm.TypeKey(activation.Type)
                ? source : Vm.MemoryAddress(Vm.AsPointer(source), activation.Type);
            return CallActivationConstructor(activation, receiver);
        }
        throw Vm.FrameworkFailure(caller, IlExecutionKind.Denied, "invalid activation handle or signature");
    }

    private object? CallActivationConstructor(Activation activation, object receiver)
    {
        var ctor = new MethodReference(".ctor", activation.Constructor!.ReturnType, activation.Type) { HasThis = true };
        return Vm.Call(ctor, GenericContext.Empty, receiver, [], reflectedDefinition: activation.Constructor);
    }
}
