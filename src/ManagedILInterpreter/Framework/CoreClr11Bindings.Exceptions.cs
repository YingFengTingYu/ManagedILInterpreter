using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private readonly ConditionalWeakTable<GuestObject, GuestStackTrace> savedTraces = new();
    private bool restoringTrace;

    internal override GuestObject ImportFault(Exception fault)
    {
        // Only carry CLI fault data into guest fields. Never hand a host exception to a guest handler.
        var type = fault.GetType();
        if (type.Assembly != typeof(Exception).Assembly || type.FullName == null ||
            Vm.Assemblies.CoreType("System.Exception").Module.GetType(type.FullName) is not { } definition)
            throw new VmFaultException("An external provider or interpreter operation failed.", fault);
        var value = new GuestObject(definition, false);
        var root = Vm.Assemblies.CoreType("System.Exception");
        value.Fields[root.Fields.Single(f => f.Name == "_message")] = fault.Message;
        value.Fields[root.Fields.Single(f => f.Name == "_HResult")] = fault.HResult;
        if (fault.InnerException is GuestException { Value: GuestObject inner })
            value.Fields[root.Fields.Single(f => f.Name == "_innerException")] = inner;
        if (fault is ArgumentException argument)
        {
            var argumentType = Vm.Assemblies.CoreType("System.ArgumentException");
            value.Fields[argumentType.Fields.Single(f => f.Name == "_paramName")] = argument.ParamName;
        }
        return value;
    }

    internal override Exception PrepareThrow(GuestObject value, Exception cause)
    {
        if (!restoringTrace) return cause;
        restoringTrace = false;
        var slot = Vm.Assemblies.CoreType("System.Exception").Fields.Single(f => f.Name == "_stackTrace");
        var token = value.Fields.GetValueOrDefault(slot) as GuestObject;
        return new RestoredGuestException(cause, token != null && savedTraces.TryGetValue(token, out var trace) ? trace : null);
    }

    private bool TryExceptionService(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Void System.Diagnostics.StackTrace::<GetStackFramesInternal>g____PInvoke|0_0(System.Runtime.CompilerServices.ObjectHandleOnStack,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var helper = (GuestObject)((VmReference)Field(args[0], "_ptr")!).Value!;
                var thrown = ((VmReference)Field(args[2], "_ptr")!).Value;
                var frames = thrown == null
                    ? IlMachine.CaptureFrames(Vm).SkipWhile(f => f.Method?.DeclaringType.Namespace == "System.Diagnostics").ToArray()
                    : Vm.ExceptionTrace(thrown)?.Frames ?? [];
                PopulateStackFrames(helper, frames, (int)args[1]! != 0);
                return true;
            case "System.Void System.Exception::GetFrozenStackTrace(System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var exception = ((VmReference)Field(args[0], "_ptr")!).Value ?? throw new NullReferenceException();
                GuestObject? snapshot = null;
                if (Vm.ExceptionTrace(exception) is { } trace)
                {
                    snapshot = new GuestObject(Vm.Assemblies.CoreType("System.Object"), false);
                    savedTraces.Add(snapshot, trace);
                }
                ((VmReference)Field(args[1], "_ptr")!).Value = snapshot;
                return true;
            case "System.Boolean System.Exception::IsImmutableAgileException(System.Exception)":
                result = false;
                return true;
            case "System.Void System.Exception::PrepareForForeignExceptionRaise()":
                restoringTrace = true;
                return true;
            default: return false;
        }
    }

    private void PopulateStackFrames(GuestObject helper, GuestStackFrame[] frames, bool source)
    {
        var type = (TypeDefinition)helper.Type;
        helper.Fields[type.Fields.Single(f => f.Name == "iFrameCount")] = frames.Length;
        Array ArrayField(string name, Func<GuestStackFrame, object?> fill)
        {
            var field = type.Fields.Single(f => f.Name == name);
            var array = Vm.NewArray(((ArrayType)field.FieldType).ElementType, GenericContext.Empty, frames.Length);
            for (int i = 0; i < frames.Length; i++)
            {
                Vm.Tick();
                array.SetValue(fill(frames[i]), i);
            }
            helper.Fields[field] = array;
            return array;
        }
        if (source) frames = frames.Select(f => Vm.Assemblies.SourceFrame(f, Vm.ReadSymbolPoint)).ToArray();
        ArrayField("rgiOffset", _ => -1);
        ArrayField("rgiILOffset", f => f.Offset);
        ArrayField("rgMethodHandle", f => f.Method is { } definition
            ? (object)MethodAddress(definition, definition.DeclaringType, null) : (nint)0);
        ArrayField("rgiMethodToken", _ => 0); // Filenames and positions come from the package's PDB reader.
        ArrayField("rgFilename", f => f.File);
        ArrayField("rgiLineNumber", f => f.Line);
        ArrayField("rgiColumnNumber", f => f.Column);
        ArrayField("rgiLastFrameFromForeignExceptionStackTrace", f => f.EndsDispatch);
    }
}
