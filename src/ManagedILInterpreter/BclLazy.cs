using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string LazyName = "System.Lazy`1";

        private sealed class LazyValue(TypeReference type, TypeReference element, BclDelegate factory, LazyThreadSafetyMode mode) : IFrameworkValue
        {
            private BclDelegate? factory = factory;
            private Exception? failure;
            private GuestStackTrace? failureTrace;
            private object? value;
            private bool initializing;
            public TypeReference Type { get; } = type;
            public bool IsValueCreated { get; private set; }

            public object? GetValue(ManagedVm vm)
            {
                if (IsValueCreated)
                {
                    return CopyElement(vm, element, value);
                }

                if (failure != null)
                {
                    throw new RestoredGuestException(failure, failureTrace);
                }
                var initializer = factory!;
                if (mode == LazyThreadSafetyMode.PublicationOnly)
                {
                    var candidate = InvokeDelegate(vm, initializer, []);
                    // A reentrant initializer can publish first, even in a single-threaded VM.
                    if (!IsValueCreated) Publish(vm, candidate);
                }
                else
                {
                    if (initializing)
                    {
                        throw new InvalidOperationException("The value factory tried to access the value of this instance.");
                    }

                    initializing = true;
                    try
                    {
                        using var boundary = new IlMachine.ExceptionBoundary();
                        Publish(vm, InvokeDelegate(vm, initializer, []));
                    }
                    catch (Exception error) when (IlMachine.Catchable(error))
                    {
                        failure = error;
                        failureTrace = vm.ExceptionTrace(error is GuestException guest ? guest.Value : error);
                        factory = null;
                        throw new RestoredGuestException(error, failureTrace);
                    }
                    finally
                    {
                        initializing = false;
                    }
                }

                return CopyElement(vm, element, value);
            }

            private void Publish(ManagedVm vm, object? candidate)
            {
                value = CopyElement(vm, element, candidate);
                factory = null;
                IsValueCreated = true;
            }
        }

        private static bool TryLazy(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method.DeclaringType is not GenericInstanceType { GenericArguments: [var element] } type ||
                !IsFrameworkGeneric(type, LazyName, element))
            {
                return false;
            }

            if (construct && method.Name == ".ctor" && method.ReturnType.MetadataType == MetadataType.Void &&
                method.Parameters.Count is 1 or 2 && IsFrameworkGeneric(method.Parameters[0].ParameterType, "System.Func`1", element))
            {
                var factory = (BclDelegate?)args[0] ?? throw new ArgumentNullException("valueFactory");
                var mode = LazyThreadSafetyMode.ExecutionAndPublication;
                if (method.Parameters.Count == 2)
                {
                    var option = method.Parameters[1].ParameterType;
                    if (CapabilityType(option, "System.Threading.LazyThreadSafetyMode", "System.Threading"))
                    {
                        mode = (LazyThreadSafetyMode)(int)args[1]!;
                        if (mode is not (LazyThreadSafetyMode.None or LazyThreadSafetyMode.PublicationOnly or LazyThreadSafetyMode.ExecutionAndPublication))
                        {
                            throw new ArgumentOutOfRangeException(nameof(mode));
                        }
                    }
                    else if (CapabilityType(option, "System.Boolean"))
                    {
                        mode = (bool)args[1]! ? LazyThreadSafetyMode.ExecutionAndPublication : LazyThreadSafetyMode.None;
                    }
                    else
                    {
                        return false;
                    }
                }

                result = new LazyValue(type, element, factory, mode);
                return true;
            }

            if (target is not LazyValue lazy || method.HasParameters || !Matches(type, lazy.Type))
            {
                return false;
            }

            switch (method.Name)
            {
                case "get_Value" when Matches(method.ReturnType, element): result = lazy.GetValue(vm); return true;
                case "get_IsValueCreated" when CapabilityType(method.ReturnType, "System.Boolean"): result = lazy.IsValueCreated; return true;
                default: return false;
            }
        }
    }
}
