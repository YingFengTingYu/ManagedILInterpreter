using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string SocketErrorName = "System.Net.Sockets.SocketError";
        private const string AddressFamilyName = "System.Net.Sockets.AddressFamily";
        private const string SocketExceptionName = "System.Net.Sockets.SocketException";
        private const string Win32ExceptionName = "System.ComponentModel.Win32Exception";
        private const string ExternalExceptionName = "System.Runtime.InteropServices.ExternalException";

        private static bool IsFrameworkErrorType(TypeReference type, string name) =>
            type.FullName == name && FrameworkTypeDefinition(type) != null;

        private static bool IsNetworkEnum(TypeReference type) =>
            type.FullName is SocketErrorName or AddressFamilyName && FrameworkTypeDefinition(type) != null;

        private static string NetworkEnumText(TypeReference type, int number, string? format) =>
            type.FullName == SocketErrorName ? ((SocketError)number).ToString(format) : ((AddressFamily)number).ToString(format);

        internal static bool IsSocketExceptionApi(MethodReference site)
        {
            if (!site.HasThis || site.ExplicitThis || site.CallingConvention != MethodCallingConvention.Default ||
                site is MethodSpecification || site.HasGenericParameters) return false;

            var owner = site.DeclaringType;
            if (IsFrameworkErrorType(owner, SocketExceptionName))
            {
                if (site.Name == ".ctor") return site.Parameters is [{ ParameterType: var code }] &&
                    CapabilityType(code, "System.Int32") && CapabilityType(site.ReturnType, "System.Void");
                return site.Parameters.Count == 0 && site.Name switch
                {
                    "get_SocketErrorCode" => IsFrameworkErrorType(site.ReturnType, SocketErrorName),
                    "get_ErrorCode" => CapabilityType(site.ReturnType, "System.Int32"),
                    "get_Message" => CapabilityType(site.ReturnType, "System.String"),
                    _ => false
                };
            }
            return site.Parameters.Count == 0 && CapabilityType(site.ReturnType, "System.Int32") &&
                (site.Name == "get_NativeErrorCode" && IsFrameworkErrorType(owner, Win32ExceptionName) ||
                 site.Name == "get_ErrorCode" && IsFrameworkErrorType(owner, ExternalExceptionName));
        }

        private static bool TrySocketException(MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!IsSocketExceptionApi(site)) return false;
            switch (site.Name, target)
            {
                case (".ctor", null) when construct && args is [int code]:
                    result = new SocketException(code); return true;
                case ("get_SocketErrorCode", SocketException error):
                    result = (int)error.SocketErrorCode; return true;
                case ("get_NativeErrorCode", Win32Exception error):
                    result = error.NativeErrorCode; return true;
                case ("get_ErrorCode", ExternalException error):
                    result = error.ErrorCode; return true;
                case ("get_Message", SocketException error):
                    result = error.Message; return true;
                default: return false;
            }
        }
    }
}
