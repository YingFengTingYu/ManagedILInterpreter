using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private enum DelegateBinding { Direct, OpenInstance, ClosedStatic }
        private sealed record Invocation(object? Target, VmFunction? Function,
            DelegateBinding Binding = DelegateBinding.Direct, MethodDefinition? Definition = null, ExprLambda? Lambda = null,
            bool ResumeTask = false, RuntimeAwaitRegistration? AwaitRegistration = null, BclMethod? ReflectedMethod = null,
            Action<object?>? SourceContinuation = null, bool CallSiteUpdate = false, ObjectArrayThunk? ArrayThunk = null);

        private static object DelegateMethod(ManagedVm vm, BclDelegate bound)
        {
            var last = bound.CallAt(bound.Count - 1);
            if (last.ReflectedMethod is { } reflected) return reflected;
            var body = vm.DescribePointer(last.Function ?? throw new VmFaultException("A mod expression delegate has no package method."),
                last.Target, last.Definition);
            return new BclMethod(body.Method, body.Type, body.Type, body.Arguments);
        }

        internal static bool TryDescribeDelegate(ManagedVm vm, object? target, int index,
            out (object Leaf, object? Target, MethodDefinition? Method, TypeReference? Owner, TypeReference[]? Arguments, bool Open, int Count) descriptor)
        {
            descriptor = default;
            if (target is not BclDelegate bound || (uint)index >= (uint)bound.Count) return false;
            var invocation = bound.CallAt(index);
            var body = invocation.Function is { } function
                ? vm.DescribePointer(function, invocation.Target, invocation.Definition)
                : default;
            descriptor = (bound.Leaf(index), invocation.Target, body.Method, body.Type, body.Arguments,
                invocation.Binding == DelegateBinding.OpenInstance, bound.Count);
            return true;
        }

        internal static bool TryDelegate(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (target is BclDelegate callback && method.Name == "Invoke")
            {
                result = InvokeDelegate(vm, callback, args, transferLast: true);
                return true;
            }
            var owner = OpenName(method.DeclaringType);
            if (TryDelegateEnumeration(vm, method, target, args, out result) ||
                TryMulticast(vm, method, target, args, out result))
            {
                return true;
            }
            if (method.Name == "CreateDelegate" && TryCreateDelegate(vm, method, target, args, out result))
            {
                return true;
            }

            if (method.FullName == "System.Reflection.MethodInfo System.Reflection.RuntimeReflectionExtensions::GetMethodInfo(System.Delegate)" &&
                !method.HasThis && args.Length == 1)
            {
                ArgumentNullException.ThrowIfNull(args[0], "del");
                if (args[0] is not BclDelegate source) return false;
                result = DelegateMethod(vm, source);
                return true;
            }
            if (target is BclDelegate bound && owner is "System.Delegate" or "System.MulticastDelegate" && args.Length == 0)
            {
                var last = bound.CallAt(bound.Count - 1);
                switch (method.Name)
                {
                    case "get_Target": result = last.Target; return true;
                    case "get_Method": result = DelegateMethod(vm, bound); return true;
                    case "GetInvocationList":
                        var entries = vm.NewArray(((ArrayType)method.ReturnType).ElementType, GenericContext.Empty, bound.Count);
                        vm.ChargeBlock(bound.Count);
                        for (int i = 0; i < bound.Count; i++)
                        {
                            entries.SetValue(bound.Leaf(i), i);
                        }

                        result = entries; return true;
                }
            }
            if (construct && args is [_, VmFunction pointer] && method.Name == ".ctor")
            {
                bool delegateType = owner == "System.Action" || owner.StartsWith("System.Action`", StringComparison.Ordinal)
                    || owner.StartsWith("System.Func`", StringComparison.Ordinal) || owner is "System.Predicate`1"
                    or "System.Comparison`1" or "System.EventHandler" or "System.EventHandler`1" or "System.EventHandler`2"
                    or "System.Converter`2" or WeakTableCallbackName
                    || method.DeclaringType is GenericInstanceType { GenericArguments.Count: 2 } spanAction &&
                        CapabilityType(spanAction.ElementType, "System.Buffers.SpanAction`2", "System.Memory") &&
                        method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Default &&
                        !method.HasGenericParameters && CapabilityType(method.ReturnType, "System.Void") &&
                        method.Parameters is [var instance, var address] && CapabilityType(instance.ParameterType, "System.Object") &&
                        CapabilityType(address.ParameterType, "System.IntPtr")
                    || owner == "System.AssemblyLoadEventHandler" && method.HasThis && ValidScalarSignature(method) &&
                        method.FullName == "System.Void System.AssemblyLoadEventHandler::.ctor(System.Object,System.IntPtr)"
                    || owner == "System.ResolveEventHandler" && method.HasThis && ValidScalarSignature(method) &&
                        method.FullName == "System.Void System.ResolveEventHandler::.ctor(System.Object,System.IntPtr)"
                    || IsThreadDelegateConstructor(method)
                    || ReflectionType(method.DeclaringType, TypeFilterName) && method.HasThis && ValidScalarSignature(method) &&
                        method.FullName == "System.Void System.Reflection.TypeFilter::.ctor(System.Object,System.IntPtr)"
                    || vm.FindGuestType(method.DeclaringType)?.BaseType?.FullName == "System.MulticastDelegate";
                if (!delegateType)
                {
                    return false;
                }

                var entry = new Invocation(args[0], pointer, Definition: pointer.Definition);
                result = new BclDelegate(vm.ResolveType(method.DeclaringType, generics), DescribeFrameworkDelegate(vm, entry, pointer.Virtual));
                return true;
            }
            if (target is BclDelegate dynamicCallback && IsDynamicInvoke(method) && args is [null or object[]])
            {
                result = InvokeDynamicDelegate(vm, dynamicCallback, (object?[]?)args[0] ?? []);
                return true;
            }
            return false;
        }

        private static object? InvokeDelegate(ManagedVm vm, BclDelegate callback, object?[] args, bool transferLast = false)
        {
            object? result = null;
            for (int i = 0; i < callback.Count; i++)
            {
                var call = callback.CallAt(i);
                vm.Tick();
                if (call.Lambda is { } lambda) { result = EvaluateLambda(vm, lambda, args); continue; }
                if (call.CallSiteUpdate) { result = InvokeCallSiteUpdate(vm, callback.Type, args); continue; }
                if (call.ArrayThunk is { } thunk) { result = InvokeObjectArrayThunk(vm, thunk, args); continue; }
                if (call.ResumeTask)
                {
                    ((GuestTask)call.Target!).Resume(vm, AwaitProducer.Guest);
                    continue;
                }
                if (call.AwaitRegistration is { } registration)
                {
                    registration.Resume();
                    continue;
                }
                if (call.SourceContinuation is { } complete)
                {
                    complete(args[0]);
                    continue;
                }

                var function = call.Function!;
                var site = function.InvocationSite;
                object? receiver = call.Target;
                var inputs = args;
                if (call.Binding == DelegateBinding.OpenInstance) { receiver = args[0]; inputs = args[1..]; }
                if (call.Binding == DelegateBinding.ClosedStatic) { receiver = null; inputs = [call.Target, .. args]; }
                if (transferLast && i == callback.Count - 1)
                {
                    return new TailTransfer(site.Method, site.Generics, receiver, inputs, function.Virtual, site.Constraint)
                    { Definition = call.Definition };
                }

                result = vm.Call(site.Method, site.Generics, receiver, inputs, function.Virtual, site.Constraint, call.Definition);
            }
            return result;
        }

    }
}
