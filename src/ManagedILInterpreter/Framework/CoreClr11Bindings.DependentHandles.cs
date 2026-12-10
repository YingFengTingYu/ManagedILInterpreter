using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    // The ephemeron permits a dependent that points back to the target.
    private sealed class DependentSlot
    {
        private sealed class Box(object? value) { internal object? Value = value; }
        private readonly ConditionalWeakTable<object, Box> pairs = new();
        private WeakReference<object>? target;
        internal object? Target => target?.TryGetTarget(out var key) == true ? key : null;

        internal DependentSlot(object? key, object? value)
        {
            if (key == null) return;
            pairs.Add(key, new Box(value));
            target = new(key);
        }

        internal object? Get(object? key) => key != null && pairs.TryGetValue(key, out var box) ? box.Value : null;
        internal void Set(object? value)
        {
            if (Target is { } key) pairs.GetValue(key, _ => new Box(null)).Value = value;
        }

        internal void Clear() { pairs.Clear(); target = null; }
    }

    private bool TryDependentHandle(MethodDefinition method, object?[] arguments, out object? result)
    {
        result = null;
        if (method.DeclaringType.FullName != "System.Runtime.DependentHandle" || !method.IsInternalCall) return false;
        if (BindingSignature(method) == "System.IntPtr System.Runtime.DependentHandle::InternalAlloc(System.Object,System.Object)")
        {
            var value = new DependentSlot(arguments[0], arguments[1]);
            result = new VmReference(() => value.Target, _ => throw new VmFaultException("Read-only dependent target."),
                method.Module.TypeSystem.Object, value);
            return true;
        }
        if (arguments.Length == 0 || arguments[0] is not VmReference { Owner: DependentSlot slot }) return false;
        switch (BindingSignature(method))
        {
            case "System.Object System.Runtime.DependentHandle::InternalGetTargetAndDependent(System.IntPtr,System.Object&)":
                result = slot.Target;
                ((VmReference)arguments[1]!).Value = slot.Get(result);
                return true;
            case "System.Object System.Runtime.DependentHandle::InternalGetDependent(System.IntPtr)":
                result = slot.Get(slot.Target); return true;
            case "System.Void System.Runtime.DependentHandle::InternalSetDependent(System.IntPtr,System.Object)":
                slot.Set(arguments[1]); return true;
            case "System.Void System.Runtime.DependentHandle::InternalSetTargetToNull(System.IntPtr)":
                slot.Clear(); return true;
            case "System.Boolean System.Runtime.DependentHandle::InternalFree(System.IntPtr)":
                slot.Clear(); result = true; return true;
            default: return false;
        }
    }
}
