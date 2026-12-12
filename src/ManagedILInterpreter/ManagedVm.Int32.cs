using Mono.Cecil;

namespace ManagedILInterpreter;

internal partial class ManagedVm
{
    private struct Int32Budget(ManagedVm vm) : IInt32Budget
    {
        internal List<GuestStackFrame>? Frames;
        public void Tick() => vm.Tick();
        public void EnterCall()
        {
            vm.CheckHostStack();
            vm.Tick(); // DispatchCall charges one tick in addition to the call opcode.
        }
        public void Fault(MethodDefinition method, int instruction) =>
            (Frames ??= []).Add(new(method, method.Body.Instructions[instruction].Offset));
    }

    private bool TryRunInt32(MethodDefinition method, object?[] values, out int result)
    {
        result = 0;
        var state = validation.GetValue(method, static _ => new());
        if (!state.CheckedInt32)
        {
            // The outer dispatch already ran module/type initialization. Only inline
            // validated, direct calls on that same type, with no host overrides.
            if (GetType() == typeof(ManagedVm) && assemblies.IsFixedImage(method.Module) &&
                !PackageAssemblies.IsFramework(method.Module.Assembly.Name) &&
                Int32Plan.HasSignature(method))
                state.Int32 = Int32Plan.TryCreate(method, m => validation.TryGetValue(m, out var entry) && entry.Body);
            state.CheckedInt32 = true;
        }
        // Leave dynamic depth failures to ordinary dispatch, at the actual call site.
        if (state.Int32 is not { } plan || plan.Depth - 1 > limits.MaximumCallDepth - depth ||
            values.Length != method.Parameters.Count) return false;
        CheckHostStack();
        var data = new int[plan.Slots];
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is not int arg) return false;
            data[i] = arg;
        }
        var budget = new Int32Budget(this);
        try
        {
            result = plan.Run(ref budget, data);
            return true;
        }
        catch (VmLimitException error)
        {
            RememberTrace(error, null, [.. budget.Frames!, .. IlMachine.CaptureFrames(this)], false, false);
            throw;
        }
    }
}
