using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class WaitEvent(TypeReference type, bool set, bool autoReset) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public bool Signaled = set;
            public bool Closed;
            public void Consume()
            {
                if (autoReset)
                {
                    Signaled = false;
                }
            }
            public void CheckOpen()
            {
                if (Closed)
                {
                    throw new ObjectDisposedException(Type.Name);
                }
            }
        }

        private static bool WaitType(TypeReference type) =>
            type.FullName is "System.Threading.WaitHandle" or "System.Threading.EventWaitHandle" or "System.Threading.ManualResetEvent" or
                "System.Threading.AutoResetEvent" or "System.Threading.ManualResetEventSlim" &&
            CapabilityType(type, type.FullName, "System.Threading");

        internal static bool IsWaitEventApi(MethodReference method)
        {
            if (!WaitType(method.DeclaringType) || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method is MethodSpecification)
            {
                return false;
            }

            var owner = method.DeclaringType.FullName;
            bool slim = owner == "System.Threading.ManualResetEventSlim";
            bool returnsVoid = CapabilityType(method.ReturnType, "System.Void");
            bool returnsBool = CapabilityType(method.ReturnType, "System.Boolean");
            var p = method.Parameters;
            if (!method.HasThis)
            {
                if (owner != "System.Threading.WaitHandle" || p.Count == 0 || p[0].ParameterType is not ArrayType { IsVector: true } array ||
                    !CapabilityType(array.ElementType, owner, "System.Threading"))
                {
                    return false;
                }

                return (method.Name == "WaitAny" && CapabilityType(method.ReturnType, "System.Int32") ||
                                        method.Name == "WaitAll" && returnsBool) && WaitTimeoutShape(method, 1, true);
            }
            return method.Name switch
            {
                ".ctor" when returnsVoid && slim => p.Count == 0 || p is [var set] && CapabilityType(set.ParameterType, "System.Boolean") ||
                    p is [var initial, var spin] && CapabilityType(initial.ParameterType, "System.Boolean") && CapabilityType(spin.ParameterType, "System.Int32"),
                ".ctor" when returnsVoid && owner == "System.Threading.EventWaitHandle" => p is [var state, var mode] &&
                    CapabilityType(state.ParameterType, "System.Boolean") && CapabilityType(mode.ParameterType, "System.Threading.EventResetMode", "System.Threading"),
                ".ctor" when returnsVoid && owner is "System.Threading.AutoResetEvent" or "System.Threading.ManualResetEvent" =>
                    p is [var set] && CapabilityType(set.ParameterType, "System.Boolean"),
                "Dispose" => p.Count == 0 && returnsVoid,
                "Close" => !slim && p.Count == 0 && returnsVoid,
                "get_IsSet" => slim && p.Count == 0 && returnsBool,
                "Set" or "Reset" => owner != "System.Threading.WaitHandle" && p.Count == 0 && (slim ? returnsVoid : returnsBool),
                "WaitOne" => !slim && returnsBool && WaitTimeoutShape(method, 0, true),
                "Wait" => slim && (p.Count == 0 ? returnsVoid : returnsBool && WaitTimeoutShape(method, 0, false)),
                _ => false
            };
        }

        private static bool WaitTimeoutShape(MethodReference method, int first, bool exitContext)
        {
            var p = method.Parameters;
            if (p.Count == first)
            {
                return true;
            }

            if (p.Count > first + 1 && (!exitContext || p.Count != first + 2 || !CapabilityType(p[first + 1].ParameterType, "System.Boolean")))
            {
                return false;
            }

            return CapabilityType(p[first].ParameterType, "System.Int32") || CapabilityType(p[first].ParameterType, "System.TimeSpan");
        }

        private static bool TryWaitEvent(MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (target is WaitEvent disposable && method.HasThis && method.Name == "Dispose" && args.Length == 0 &&
                CapabilityType(method.DeclaringType, "System.IDisposable") && CapabilityType(method.ReturnType, "System.Void"))
            {
                disposable.Closed = true;
                return true;
            }
            if (!IsWaitEventApi(method))
            {
                return false;
            }

            if (construct && method.Name == ".ctor")
            {
                bool auto = method.DeclaringType.Name == "AutoResetEvent";
                if (args is [_, int setting])
                {
                    if (method.DeclaringType.Name == "EventWaitHandle")
                    {
                        if (setting is < 0 or > 1)
                        {
                            throw new ArgumentException("Invalid event reset mode.");
                        }

                        auto = setting == 0;
                    }
                    else if (setting is < 0 or > 2047)
                    {
                        throw new ArgumentOutOfRangeException("spinCount");
                    }
                }
                result = new WaitEvent(method.DeclaringType, args.Length > 0 && args[0] is true, auto);
                return true;
            }
            if (!method.HasThis)
            {
                ArgumentNullException.ThrowIfNull(args[0], "waitHandles");
                if (args[0] is not Array array || array.Length == 0)
                {
                    throw new ArgumentException("The wait handle array is empty.");
                }

                if (array.Length > 64)
                {
                    throw new NotSupportedException("At most 64 handles can be waited on together.");
                }

                int timeout = WaitMilliseconds(args, 1);
                var events = new WaitEvent[array.Length];
                for (int i = 0; i < events.Length; i++)
                {
                    var item = array.GetValue(i) ?? throw new ArgumentNullException("waitHandles");
                    events[i] = item as WaitEvent ?? throw new ArgumentException("Expected a guest wait handle.");
                    events[i].CheckOpen();
                }
                if (method.Name == "WaitAll")
                {
                    if (events.Distinct().Count() != events.Length)
                    {
                        throw new DuplicateWaitObjectException();
                    }

                    var all = events.All(e => e.Signaled);
                    CheckWaitResult(all, timeout);
                    if (all)
                    {
                        foreach (var e in events)
                        {
                            e.Consume();
                        }
                    }

                    result = all;
                }
                else
                {
                    int signaled = Array.FindIndex(events, e => e.Signaled);
                    CheckWaitResult(signaled >= 0, timeout);
                    if (signaled >= 0)
                    {
                        events[signaled].Consume();
                    }

                    result = signaled >= 0 ? signaled : WaitHandle.WaitTimeout;
                }
                return true;
            }
            if (target is not WaitEvent wait)
            {
                return false;
            }

            if (method.Name is "Dispose" or "Close") { wait.Closed = true; return true; }
            if (method.Name == "get_IsSet") { result = wait.Signaled; return true; }
            wait.CheckOpen();
            switch (method.Name)
            {
                case "Set" or "Reset":
                    wait.Signaled = method.Name == "Set";
                    if (method.ReturnType.MetadataType == MetadataType.Boolean)
                    {
                        result = true;
                    }

                    return true;
                case "WaitOne" or "Wait":
                    int timeout = WaitMilliseconds(args, 0);
                    CheckWaitResult(wait.Signaled, timeout);
                    if (method.ReturnType.MetadataType == MetadataType.Boolean)
                    {
                        result = wait.Signaled;
                    }

                    if (wait.Signaled)
                    {
                        wait.Consume();
                    }

                    return true;
                default: return false;
            }
        }

        private static int WaitMilliseconds(object?[] args, int index)
        {
            if (index == args.Length)
            {
                return Timeout.Infinite;
            }

            long value = args[index] is TimeSpan span ? (long)span.TotalMilliseconds : (int)args[index]!;
            if (value is < Timeout.Infinite or > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException("timeout");
            }

            return (int)value;
        }

        private static void CheckWaitResult(bool ready, int timeout)
        {
            if (!ready && timeout == Timeout.Infinite)
            {
                throw new PlatformNotSupportedException("An unsignaled event cannot block the single mod thread indefinitely.");
            }
        }
    }
}
