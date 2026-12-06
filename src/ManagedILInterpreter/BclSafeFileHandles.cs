using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string SafeFileHandleName = "Microsoft.Win32.SafeHandles.SafeFileHandle";
        private sealed class EmptyFileHandle(TypeReference type, nint value) : IFrameworkValue
        {
            public TypeReference Type => type;
            public nint Value => value;
            public bool Closed { get; set; }
        }

        internal static bool IsEmptyFileHandleApi(MethodReference method)
        {
            if (!method.HasThis || !ScalarPlatformType(method.DeclaringType))
            {
                return false;
            }

            var owner = method.DeclaringType.FullName;
            if (owner is not (SafeFileHandleName or "System.Runtime.InteropServices.SafeHandle" or
                "Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid" or "System.IDisposable"))
            {
                return false;
            }

            if (method.Name == ".ctor" && owner == SafeFileHandleName && method.ReturnType.MetadataType == MetadataType.Void)
            {
                return method.Parameters.Count == 0 || method.Parameters is
                                [{ ParameterType.MetadataType: MetadataType.IntPtr }, { ParameterType.MetadataType: MetadataType.Boolean }];
            }

            if (method.Parameters.Count != 0)
            {
                return false;
            }

            return (method.Name, method.ReturnType.MetadataType) is ("get_IsInvalid" or "get_IsClosed", MetadataType.Boolean)
                            or ("Close" or "Dispose" or "SetHandleAsInvalid", MetadataType.Void) or ("DangerousGetHandle", MetadataType.IntPtr);
        }

        private static bool TryEmptyFileHandle(MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!IsEmptyFileHandleApi(method))
            {
                return false;
            }

            if (construct && method.Name == ".ctor")
            {
                var value = args.Length == 0 ? nint.Zero : (nint)args[0]!;
                if (value != 0 && value != -1)
                {
                    throw new PlatformNotSupportedException("A mod cannot wrap an operating-system file handle.");
                }

                result = new EmptyFileHandle(method.DeclaringType, value);
                return true;
            }
            if (target is not EmptyFileHandle handle)
            {
                return false;
            }

            switch (method.Name)
            {
                case "get_IsInvalid": result = true; return true;
                case "get_IsClosed": result = handle.Closed; return true;
                case "DangerousGetHandle": result = handle.Value; return true;
                case "SetHandleAsInvalid" or "Close" or "Dispose": handle.Closed = true; return true;
                default: return false;
            }
        }
    }
}
