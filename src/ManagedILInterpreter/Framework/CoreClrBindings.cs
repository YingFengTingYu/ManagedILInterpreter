using Mono.Cecil;

namespace ManagedILInterpreter;

internal readonly record struct FrameworkIlMemo(bool Hit, object? Value, Action<object?>? Remember = null);

// Runtime data belongs to one VM. Method/field hooks are called only for verified images.
internal abstract class CoreClrBindings(ManagedVm vm)
{
    protected ManagedVm Vm { get; } = vm;
    internal abstract int PointerSize { get; }
    internal abstract MethodReference ArrayInterfaceTarget(MethodDefinition slot, GenericInstanceType contract);
    internal virtual bool HasTimers => false;
    internal virtual bool FireNextTimer() => false;
    internal virtual bool IsExport(VmPointer pointer) => false;
    internal virtual object? InvokeExport(MethodDefinition caller, CallSite signature, VmPointer pointer, object?[] arguments) =>
        throw Vm.FrameworkFailure(caller, IlExecutionKind.Denied, "unregistered export");
    internal abstract void InitializeSession();
    internal abstract GuestObject ImportFault(Exception fault);
    internal virtual Exception PrepareThrow(GuestObject value, Exception cause) => cause;
    internal virtual string? Inspect(MethodDefinition method) => null;
    internal virtual VmReference? TypedAddress(VmPointer pointer, TypeReference type, bool readOnly) => null;
    internal abstract bool TryCall(MethodDefinition method, GenericContext context, object? target,
        object?[] arguments, out object? result);
    internal virtual FrameworkIlMemo MemoizeIl(MethodDefinition method, object? target, object?[] arguments) => default;
    internal abstract bool TryReadField(FieldDefinition field, object? target, out object? result);
    internal virtual bool TryWriteField(FieldDefinition field, object? target, object? value) => false;
    internal abstract VmReference? FieldAddress(FieldDefinition field, object? target);
    internal abstract bool TryConstruct(TypeDefinition definition, MethodReference ctor, object?[] args, out object? result);
    internal abstract object FieldToken(FieldDefinition field);
    internal abstract object TypeToken(TypeReference type);
}
