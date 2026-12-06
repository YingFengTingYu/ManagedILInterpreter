using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string CancellationRegistrationName = "System.Threading.CancellationTokenRegistration";

        internal readonly record struct GuestCancellationCallback(Action<ManagedVm>? Invoke, GuestCancellationSource? LinkedSource = null);

        internal readonly record struct GuestCancellationRegistration(
            GuestCancellationSource? Source, LinkedListNode<GuestCancellationCallback>? Node)
        {
            internal object Token => Source is null ? CancellationToken.None : Source.Token;

            internal bool Unregister()
            {
                if (Node?.List == null)
                {
                    return false;
                }

                RemoveCancellationCallback(Node);
                return true;
            }
        }

        private static GuestCancellationCallback RemoveCancellationCallback(LinkedListNode<GuestCancellationCallback> node)
        {
            node.List!.Remove(node);
            var callback = node.Value;
            node.Value = default;
            return callback;
        }

        private static bool IsCancellationRegisterApi(MethodReference method)
        {
            var parameters = method.Parameters;
            if (!method.HasThis || !IsCancellationRegistration(method.ReturnType) || parameters.Count == 0)
            {
                return false;
            }

            int arity = CancellationCallbackArity(parameters[0].ParameterType);
            bool StateArgument() => parameters.Count > 1 && CapabilityType(parameters[1].ParameterType, "System.Object");
            bool ContextArgument() => CapabilityType(parameters[^1].ParameterType, "System.Boolean");
            return (method.Name, arity) switch
            {
                ("Register", 0) => parameters.Count == 1 || parameters.Count == 2 && ContextArgument(),
                ("Register", 1) => StateArgument() && (parameters.Count == 2 || parameters.Count == 3 && ContextArgument()),
                ("Register", 2) or ("UnsafeRegister", 1 or 2) => parameters.Count == 2 && StateArgument(),
                _ => false
            };
        }

        private static int CancellationCallbackArity(TypeReference type)
        {
            if (CapabilityType(type, "System.Action"))
            {
                return 0;
            }
            if (type is not GenericInstanceType callback || callback.GenericArguments.Count == 0 ||
                !CapabilityType(callback.GenericArguments[0], "System.Object"))
            {
                return -1;
            }

            return callback.GenericArguments.Count switch
            {
                1 when CapabilityType(callback.ElementType, "System.Action`1") => 1,
                2 when CapabilityType(callback.ElementType, "System.Action`2") && IsCancellationToken(callback.GenericArguments[1]) => 2,
                _ => -1
            };
        }

        private static GuestCancellationRegistration RegisterCancellationCallback(ManagedVm vm, MethodReference method, object token, object?[] args)
        {
            var callback = (BclDelegate)(args[0] ?? throw new ArgumentNullException("callback"));
            // The guest has no ambient execution or synchronization context. All
            // overloads run guest code on the VM that requests cancellation.
            object?[] callbackArgs = CancellationCallbackArity(method.Parameters[0].ParameterType) switch
            {
                0 => [],
                1 => [args[1]],
                _ => [args[1], token]
            };
            if (CancellationRequested(token))
            {
                InvokeDelegate(vm, callback, callbackArgs);
                return default;
            }

            return token is GuestCancellationToken guest ?
                guest.Source.AddCallback(new GuestCancellationCallback(active => InvokeDelegate(active, callback, callbackArgs))) : default;
        }

        private static GuestCancellationRegistration RegisterLinkedCancellation(ManagedVm vm, object token, GuestCancellationSource linkedSource)
        {
            if (CancellationRequested(token))
            {
                linkedSource.Cancel(vm, false);
                return default;
            }

            return token is GuestCancellationToken guest ?
                guest.Source.AddCallback(new GuestCancellationCallback(null, linkedSource)) : default;
        }

        internal static bool IsCancellationRegistration(TypeReference type) =>
            CapabilityType(type, CancellationRegistrationName, "System.Threading");

        private static bool IsCancellationValueTask(TypeReference type) =>
            type is not TypeSpecification && type.FullName == ValueTaskName && TaskContractType(type);

        private static bool IsCancellationRegistrationApi(MethodReference method)
        {
            var parameters = method.Parameters;
            if (!method.HasThis)
            {
                return method.Name is "op_Equality" or "op_Inequality" && CapabilityType(method.ReturnType, "System.Boolean") &&
                    parameters is [{ ParameterType: var left }, { ParameterType: var right }] &&
                    IsCancellationRegistration(left) && IsCancellationRegistration(right);
            }
            return method.Name switch
            {
                "Dispose" => parameters.Count == 0 && CapabilityType(method.ReturnType, "System.Void"),
                "DisposeAsync" => parameters.Count == 0 && IsCancellationValueTask(method.ReturnType),
                "get_Token" => parameters.Count == 0 && IsCancellationToken(method.ReturnType),
                "Unregister" => parameters.Count == 0 && CapabilityType(method.ReturnType, "System.Boolean"),
                "GetHashCode" => parameters.Count == 0 && CapabilityType(method.ReturnType, "System.Int32"),
                "Equals" => CapabilityType(method.ReturnType, "System.Boolean") && parameters is [{ ParameterType: var other }] &&
                    (IsCancellationRegistration(other) || CapabilityType(other, "System.Object")),
                _ => false
            };
        }

        private static bool TryCancellationRegistration(MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!method.HasThis)
            {
                result = (method.Name == "op_Equality") == Equals(args[0], args[1]);
                return true;
            }
            if (target is not GuestCancellationRegistration registration)
            {
                return false;
            }

            switch (method.Name)
            {
                case "Dispose": registration.Unregister(); return true;
                case "DisposeAsync":
                    registration.Unregister();
                    result = new GuestAwaitable(method.ReturnType, null, null);
                    return true;
                case "get_Token": result = registration.Token; return true;
                case "Unregister": result = registration.Unregister(); return true;
                case "GetHashCode": result = registration.GetHashCode(); return true;
                case "Equals": result = registration.Equals(args[0]); return true;
                default: return false;
            }
        }

        private static bool TryCancellationDisposal(ManagedVm vm, MethodReference method, object? target, out object? result)
        {
            result = null;
            if (!method.HasThis || method.Parameters.Count != 0 || !CancellationSignature(method))
            {
                return false;
            }
            if (method.Name == "Dispose" && CapabilityType(method.DeclaringType, "System.IDisposable") &&
                CapabilityType(method.ReturnType, "System.Void"))
            {
                if (target is GuestCancellationRegistration registration)
                {
                    registration.Unregister();
                    return true;
                }
                if (CancellationSource(target) is { } source)
                {
                    DisposeCancellationSource(vm, source);
                    return true;
                }
            }
            if (method.Name == "DisposeAsync" && target is GuestCancellationRegistration asynchronous &&
                CapabilityType(method.DeclaringType, "System.IAsyncDisposable") && IsCancellationValueTask(method.ReturnType))
            {
                asynchronous.Unregister();
                result = new GuestAwaitable(method.ReturnType, null, null);
                return true;
            }
            return false;
        }
    }
}
