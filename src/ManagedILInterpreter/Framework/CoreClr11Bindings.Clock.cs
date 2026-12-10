using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private static VmPointer OpaqueToken() => new(new object(), 0, 0, (_, _, _) => throw new VmFaultException("Opaque runtime token."));
    private readonly VmPointer clockModule = OpaqueToken();
    private readonly VmPointer fileTime = OpaqueToken();

    private bool MatchesName(object? input, string name, Encoding encoding)
    {
        var pointer = Vm.AsPointer(input);
        byte[] expected = encoding.GetBytes(name + "\0");
        if (!pointer.CanAccess(expected.Length)) return false;
        var actual = new byte[expected.Length];
        pointer.Access(actual, false);
        return actual.AsSpan().SequenceEqual(expected);
    }

    private bool TryClockService(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.IntPtr Interop/Kernel32::<LoadLibraryEx>g____PInvoke|202_0(System.UInt16*,System.IntPtr,System.Int32)":
                if (!Equals(args[1], (nint)0) || !Equals(args[2], 2048) || !MatchesName(args[0], "kernel32.dll", Encoding.Unicode))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "native library loading is disabled");
                result = clockModule;
                return true;
            case "System.IntPtr Interop/Kernel32::<GetProcAddress>g____PInvoke|122_0(System.IntPtr,System.Byte*)":
                if (!Equals(args[0], clockModule)) throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "unregistered module handle");
                if (MatchesName(args[1], "GetSystemTimeAsFileTime", Encoding.ASCII)) result = fileTime;
                else { lastSystemError = 127; result = (nint)0; }
                return true;
            default: return false;
        }
    }

    internal override bool IsExport(VmPointer pointer) => pointer == fileTime || activationExports.ContainsKey(pointer);

    internal override object? InvokeExport(MethodDefinition caller, CallSite signature, VmPointer pointer, object?[] arguments)
    {
        if (activationExports.TryGetValue(pointer, out var activation))
            return InvokeActivation(caller, signature, activation, arguments);
        if (pointer != fileTime || !Vm.Assemblies.IsFrameworkImage(caller.Module) || signature.HasThis ||
            Vm.ResolveType(signature.ReturnType, GenericContext.Empty).MetadataType != MetadataType.Void ||
            signature.Parameters is not [{ ParameterType: PointerType { ElementType.MetadataType: MetadataType.UInt64 or MetadataType.Int64 } }] ||
            arguments is not [VmReference destination])
            throw Vm.FrameworkFailure(caller, IlExecutionKind.Denied, "invalid clock export invocation");
        // FILETIME for 2000-01-01 UTC plus elapsed virtual time, in 100 ns units.
        destination.Value = checked(125911584000000000UL + (ulong)VirtualTicks);
        Vm.Trace(IlExecutionKind.RuntimeBinding, caller, "virtual GetSystemTimeAsFileTime");
        return null;
    }
}
