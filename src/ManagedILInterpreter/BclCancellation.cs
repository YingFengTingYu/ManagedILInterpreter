using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string CancellationTokenName = "System.Threading.CancellationToken";

        internal readonly record struct GuestCancellationToken(GuestCancellationSource Source);

        internal static bool IsCancellationToken(TypeReference type) =>
            CapabilityType(type, CancellationTokenName, "System.Threading") ||
            type is not TypeSpecification && type.FullName == CancellationTokenName && TaskContractType(type);

        private static bool CancellationCanBeCanceled(object token) =>
            token is GuestCancellationToken || ((CancellationToken)token).CanBeCanceled;

        private static bool CancellationRequested(object token) =>
            token is GuestCancellationToken guest ? guest.Source.IsCancellationRequested : ((CancellationToken)token).IsCancellationRequested;

        private static bool CancellationSignature(MethodReference method) =>
            method is not MethodSpecification && method.CallingConvention == MethodCallingConvention.Default &&
            !method.ExplicitThis && !method.HasGenericParameters;

        internal static bool IsCancellationApi(MethodReference method)
        {
            if (!CancellationSignature(method))
            {
                return false;
            }
            if (IsCancellationSource(method.DeclaringType))
            {
                return IsCancellationSourceApi(method);
            }
            if (IsCancellationRegistration(method.DeclaringType))
            {
                return IsCancellationRegistrationApi(method);
            }
            if (!IsCancellationToken(method.DeclaringType))
            {
                return false;
            }
            if (method.Name is "Register" or "UnsafeRegister")
            {
                return IsCancellationRegisterApi(method);
            }

            return method.FullName switch
            {
                "System.Threading.CancellationToken System.Threading.CancellationToken::get_None()" => !method.HasThis && IsCancellationToken(method.ReturnType),
                "System.Boolean System.Threading.CancellationToken::op_Equality(System.Threading.CancellationToken,System.Threading.CancellationToken)" or
                "System.Boolean System.Threading.CancellationToken::op_Inequality(System.Threading.CancellationToken,System.Threading.CancellationToken)" =>
                    !method.HasThis && method.Parameters.All(p => IsCancellationToken(p.ParameterType)) && ScalarPlatformType(method.ReturnType),
                "System.Void System.Threading.CancellationToken::.ctor(System.Boolean)" or
                "System.Boolean System.Threading.CancellationToken::get_CanBeCanceled()" or
                "System.Boolean System.Threading.CancellationToken::get_IsCancellationRequested()" or
                "System.Void System.Threading.CancellationToken::ThrowIfCancellationRequested()" or
                "System.Int32 System.Threading.CancellationToken::GetHashCode()" or
                "System.Boolean System.Threading.CancellationToken::Equals(System.Object)" or
                "System.Boolean System.Threading.CancellationToken::Equals(System.Threading.CancellationToken)" =>
                    method.HasThis && ScalarPlatformType(method.ReturnType) && method.Parameters.All(p =>
                        IsCancellationToken(p.ParameterType) || ScalarPlatformType(p.ParameterType)),
                _ => false
            };
        }

        private interface ICancellationError
        {
            object TokenValue { get; }
        }

        private sealed class GuestOperationCanceledException(TypeReference type, string? message, Exception? inner, GuestCancellationToken token)
            : OperationCanceledException(message, inner), ICancellationError, IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public object TokenValue => token;
        }

        private static CancellationToken NativeCancellationToken(object? token) => token is CancellationToken native ? native : default;

        private static object CancellationErrorToken(OperationCanceledException error) =>
            error is ICancellationError guest ? guest.TokenValue : error.CancellationToken;

        private static OperationCanceledException? CancellationError(object? value) =>
            (value is GuestObject guest ? guest.FrameworkBase : value) as OperationCanceledException;

        private static OperationCanceledException NewCancellationError(TypeReference type, string? message, Exception? inner, object token) =>
            token is GuestCancellationToken guest ? new GuestOperationCanceledException(type,
                message ?? new OperationCanceledException((string?)null).Message, inner, guest) :
                new OperationCanceledException(message, inner, (CancellationToken)token);

        private static bool TryCancellationError(MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!CapabilityType(method.DeclaringType, "System.OperationCanceledException") ||
                !method.HasThis || !CancellationSignature(method))
            {
                return false;
            }
            if (method.Name == "get_CancellationToken" && args.Length == 0 && IsCancellationToken(method.ReturnType) &&
                CancellationError(target) is { } canceled)
            {
                result = CancellationErrorToken(canceled);
                return true;
            }
            if (method.Name != ".ctor" || !CapabilityType(method.ReturnType, "System.Void") || !construct && target is not GuestObject)
            {
                return false;
            }

            var parameters = method.Parameters;
            int count = parameters.Count;
            bool hasToken = count != 0 && IsCancellationToken(parameters[^1].ParameterType);
            if (hasToken)
            {
                count--;
            }
            if (count > 2 || count != 0 && !CapabilityType(parameters[0].ParameterType, "System.String") ||
                count == 2 && !IsExceptionType(parameters[1].ParameterType))
            {
                return false;
            }

            string? message = count == 0 ? new OperationCanceledException().Message : (string?)args[0];
            Exception? inner = count == 2 ? AsException(args[1]) : null;
            var error = NewCancellationError(method.DeclaringType, message, inner, hasToken ? args[^1]! : CancellationToken.None);
            if (construct)
            {
                result = error;
            }
            else if (target is GuestObject derived)
            {
                derived.FrameworkBase = error;
                derived.ExceptionState = new(message, count == 2 ? args[1] : null);
                derived.ExceptionHResult = error.HResult;
            }
            return true;
        }

        private static bool TryCancellation(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            if (TryCancellationError(method, target, args, construct, out result) ||
                TryCancellationDisposal(vm, method, target, out result))
            {
                return true;
            }
            if (!IsCancellationApi(method))
            {
                return false;
            }
            if (IsCancellationSource(method.DeclaringType))
            {
                return TryCancellationSource(vm, method, target, args, construct, out result);
            }
            if (IsCancellationRegistration(method.DeclaringType))
            {
                return TryCancellationRegistration(method, target, args, out result);
            }

            switch (method.Name)
            {
                case "get_None": result = CancellationToken.None; return true;
                case ".ctor":
                    var initialized = new CancellationToken((bool)args[0]!);
                    if (construct)
                    {
                        result = initialized;
                    }
                    else if (target is VmReference address)
                    {
                        address.Value = initialized;
                    }
                    else
                    {
                        return false;
                    }

                    return true;
                case "op_Equality":
                case "op_Inequality":
                    result = (method.Name == "op_Equality") == Equals(args[0], args[1]); return true;
            }
            if (target is not (CancellationToken or GuestCancellationToken))
            {
                return false;
            }

            switch (method.Name)
            {
                case "get_CanBeCanceled": result = CancellationCanBeCanceled(target); return true;
                case "get_IsCancellationRequested": result = CancellationRequested(target); return true;
                case "ThrowIfCancellationRequested":
                    if (target is CancellationToken native)
                    {
                        native.ThrowIfCancellationRequested();
                    }
                    else if (CancellationRequested(target))
                    {
                        var module = method.Module;
                        var type = new TypeReference("System", "OperationCanceledException", module, module.TypeSystem.CoreLibrary);
                        throw NewCancellationError(type, new OperationCanceledException().Message, null, target);
                    }
                    return true;
                case "GetHashCode": result = target.GetHashCode(); return true;
                case "Equals": result = target.Equals(args[0]); return true;
                case "Register" or "UnsafeRegister":
                    result = RegisterCancellationCallback(vm, method, target, args);
                    return true;
                default: return false;
            }
        }
    }
}
