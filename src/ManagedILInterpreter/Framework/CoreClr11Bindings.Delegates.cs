using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private sealed class DelegateLayout
    {
        internal object? Helper;
        internal VmPointer? OpenThunk;
        internal Dictionary<FieldDefinition, object?>? NativeFields;
    }
    private sealed record PendingDelegate(object Bound, VmPointer Method);

    private readonly ConditionalWeakTable<object, DelegateLayout> delegateLayouts = new();

    private bool TryReadDelegateField(FieldDefinition field, object? target, out object? result)
    {
        result = null;
        if (field.DeclaringType.FullName != "System.Delegate" || target == null) return false;
        if (delegateLayouts.TryGetValue(target, out var allocated) &&
            allocated.NativeFields?.TryGetValue(field, out result) == true) return true;
        if (!ManagedBcl.TryDescribeDelegate(Vm, target, 0, out var leaf)) return false;
        var layout = delegateLayouts.GetOrCreateValue(target!);
        switch (field.Name)
        {
            case "_helperObject":
                if (leaf.Count > 1 && layout.Helper == null)
                {
                    var wrapper = Vm.Assemblies.CoreType("System.Delegate/Wrapper");
                    var values = Vm.NewArray(wrapper, GenericContext.Empty, leaf.Count, initializeValueElements: false);
                    var valueField = wrapper.Fields.Single(f => f.Name == "Value");
                    for (int i = 0; i < leaf.Count; i++)
                    {
                        Vm.Tick();
                        ManagedBcl.TryDescribeDelegate(Vm, target, i, out var item);
                        var slot = new GuestObject(wrapper, true);
                        slot.Fields[valueField] = item.Leaf;
                        values.SetValue(slot, i);
                    }
                    layout.Helper = values;
                }
                result = layout.Helper;
                return true;
            case "_target": result = leaf.Target; return true;
            case "_extraData": result = leaf.Count > 1 ? (nint)leaf.Count : (nint)0; return true;
            case "_methodPtrAux": result = leaf.Open ? (object)(layout.OpenThunk ??= OpaqueToken()) : (nint)0; return true;
            case "_methodPtr":
                result = leaf.Method != null && leaf.Owner != null
                    ? MethodAddress(leaf.Method, leaf.Owner, leaf.Arguments) : (layout.OpenThunk ??= OpaqueToken());
                return true;
            default: return false;
        }
    }

    internal override bool TryWriteField(FieldDefinition field, object? target, object? value)
    {
        if (target != null && field.DeclaringType.FullName == "System.Delegate" &&
            delegateLayouts.TryGetValue(target, out var allocated) && allocated.NativeFields is { } state)
        {
            if (field.Name == "_methodPtr" && value is VmPointer { Owner: PendingDelegate pending })
            {
                ManagedBcl.InitializeSingleDelegate(target, pending.Bound);
                value = pending.Method;
            }
            if (field.Name == "_extraData" && value is nint length && length > 1)
            {
                var fields = field.DeclaringType.Fields;
                if (state.GetValueOrDefault(fields.Single(f => f.Name == "_helperObject")) is not Array wrappers ||
                    (long)length > wrappers.Length)
                    throw new VmFaultException("Invalid guest delegate invocation list.");
                var entries = new object?[(int)length];
                for (int i = 0; i < entries.Length; i++)
                {
                    Vm.Tick();
                    entries[i] = Field(wrappers.GetValue(i), "Value");
                }
                ManagedBcl.InitializeDelegate(target, entries);
            }
            state[field] = value;
            return true;
        }
        if (BindingSignature(field) != "System.Object System.Delegate::_helperObject" ||
            !ManagedBcl.TryDescribeDelegate(Vm, target, 0, out var leaf) || leaf.Count != 1 ||
            value is not GuestObject info || !Vm.IsGuestAssignable(info.Type, Vm.Assemblies.CoreType("System.Reflection.MethodInfo")))
            return false;
        delegateLayouts.GetOrCreateValue(target!).Helper = info;
        return true;
    }

    private bool TryDelegateService(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Object System.RuntimeTypeHandle::InternalAllocNoChecks(System.Runtime.CompilerServices.MethodTable*)":
            case "System.Void System.RuntimeTypeHandle::InternalAlloc(System.Runtime.CompilerServices.MethodTable*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (args[0] is not VmPointer { Owner: TypeReference delegateType, Offset: 0 } ||
                    !Vm.IsGuestAssignable(delegateType, Vm.Assemblies.CoreType("System.MulticastDelegate")))
                    return false;
                var allocated = ManagedBcl.AllocateDelegate(delegateType);
                delegateLayouts.Add(allocated, new DelegateLayout { NativeFields = [] });
                if (args.Length == 2) ((VmReference)Field(args[1], "_ptr")!).Value = allocated;
                else result = allocated;
                return true;
            case "System.Int32 System.Delegate::<BindToMethodInfo>g____PInvoke|34_0(System.Runtime.CompilerServices.MethodTable*,System.Runtime.CompilerServices.MethodTable*,System.RuntimeMethodHandleInternal,System.Runtime.CompilerServices.QCallTypeHandle,System.DelegateBindingFlags,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Delegate/BindToMethodDetails*)":
                var delegateOwner = (TypeReference)((VmPointer)args[0]!).Owner;
                var function = (MethodTarget)((VmPointer)Field(args[2], "m_handle")!).Owner;
                var bindingTarget = ((VmReference)Field(args[5], "_ptr")!).Value;
                int flags = Convert.ToInt32(((GuestEnum)args[4]!).Value);
                var bound = ManagedBcl.PrepareRuntimeDelegate(Vm, delegateOwner, function.Definition, function.Owner, function.Arguments,
                    bindingTarget, flags, out bool open);
                result = bound == null ? 0 : 1;
                if (bound == null) return true;
                var details = (VmReference)args[6]!;
                var state = (GuestObject)details.Value!;
                var fields = ((TypeDefinition)state.Type).Fields;
                var address = MethodAddress(function.Definition, function.Owner, function.Arguments);
                state.Fields[fields.Single(f => f.Name == "methodPtr")] = new VmPointer(new PendingDelegate(bound, address),
                    0, 0, (_, _, _) => throw new VmFaultException("Opaque delegate binding."));
                state.Fields[fields.Single(f => f.Name == "methodPtrAux")] = open ? (object)address : (nint)0;
                details.Value = state;
                return true;
            case "System.Void* System.Delegate::GetInvokeMethod(System.Runtime.CompilerServices.MethodTable*)":
            case "System.Void* System.Delegate::GetMulticastInvoke(System.Runtime.CompilerServices.MethodTable*)":
                if (args[0] is not VmPointer { Owner: TypeReference invocationType, Offset: 0 } ||
                    !Vm.IsGuestAssignable(invocationType, Vm.Assemblies.CoreType("System.MulticastDelegate")))
                    throw new VmFaultException("Invalid guest delegate type.");
                var invoke = Vm.FindGuestType(invocationType)!.Methods.Single(m => m.Name == "Invoke");
                result = MethodAddress(invoke, invocationType, null);
                return true;
            case "System.Runtime.CompilerServices.MethodDesc* System.Delegate::GetMethodDesc(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var callback = ((VmReference)Field(args[0], "_ptr")!).Value;
                if (!ManagedBcl.TryDescribeDelegate(Vm, callback, 0, out var info) ||
                    info.Method == null || info.Owner == null || info.Count != 1)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "delegate has no single metadata method");
                result = MethodAddress(info.Method, info.Owner, info.Arguments);
                return true;
            case "System.Void System.Delegate::CreateMethodInfo(System.Runtime.CompilerServices.MethodDesc*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (args[0] is not VmPointer { Owner: MethodTarget, Offset: 0 } descriptor)
                    throw new VmFaultException("Invalid delegate method descriptor.");
                var stub = Vm.Assemblies.CoreType("System.RuntimeMethodInfoStub");
                var methodInfo = new GuestObject(stub, false);
                methodInfo.Fields.Add(stub.Fields.Single(f => f.Name == "m_value"), descriptor);
                ((VmReference)Field(args[1], "_ptr")!).Value = methodInfo;
                return true;
            default: return false;
        }
    }
}
