using Mono.Cecil;
using SourceStatus = System.Threading.Tasks.Sources.ValueTaskSourceStatus;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string IteratorBuilderName = Compiler + "AsyncIteratorMethodBuilder";
        private const string SourceNamespace = "System.Threading.Tasks.Sources";
        private const string SourceName = SourceNamespace + ".IValueTaskSource";
        private const string SourceCoreName = SourceNamespace + ".ManualResetValueTaskSourceCore`1";
        private const string SourceFlagsName = SourceNamespace + ".ValueTaskSourceOnCompletedFlags";
        private const string SourceStatusName = SourceNamespace + ".ValueTaskSourceStatus";

        // The core is a mutable guest struct. A struct copy retains the current callback and result.
        private sealed class ValueTaskSourceCore(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            private bool runAsync, completed;
            private short version;
            private object? value;
            private GuestTaskError? error;
            private Action? continuation;
            internal ValueTaskSourceCore Copy() => (ValueTaskSourceCore)MemberwiseClone();

            private void CheckToken(short token)
            {
                if (token != version) throw new InvalidOperationException();
            }

            private void Complete(ManagedVm vm)
            {
                if (completed) throw new InvalidOperationException();
                completed = true;
                if (continuation is { } resume)
                {
                    if (runAsync) vm.PostContinuation(resume);
                    else vm.RunTaskContinuation(resume);
                }
            }

            internal bool Invoke(ManagedVm vm, MethodReference method, object?[] args, out object? result)
            {
                var element = ((GenericInstanceType)Type).GenericArguments[0];
                result = null;
                switch (method.Name)
                {
                    case "get_Version": result = version; return true;
                    case "get_RunContinuationsAsynchronously": result = runAsync; return true;
                    case "set_RunContinuationsAsynchronously": runAsync = (bool)args[0]!; return true;
                    case "Reset":
                        version = unchecked((short)(version + 1));
                        completed = false;
                        continuation = null;
                        value = null;
                        error = null;
                        return true;
                    case "SetException":
                        var failure = args[0] ?? throw new ArgumentNullException("source");
                        error = new GuestTaskError(failure, vm.ExceptionTrace(failure));
                        Complete(vm);
                        return true;
                    case "SetResult":
                        value = CopyElement(vm, element, args[0]);
                        Complete(vm);
                        return true;
                    case "GetResult":
                        if (error is { } fault) throw new RestoredGuestException(AsException(fault.Value)!, fault.Trace);
                        CheckToken((short)args[0]!);
                        if (!completed) throw new InvalidOperationException();
                        result = CopyElement(vm, element, value);
                        return true;
                    case "GetStatus":
                        CheckToken((short)args[0]!);
                        var status = !completed ? SourceStatus.Pending : error == null ? SourceStatus.Succeeded :
                            CancellationError(error.Value.Value) != null ? SourceStatus.Canceled : SourceStatus.Faulted;
                        result = (int)status;
                        return true;
                    case "OnCompleted":
                        var callback = args[0] as BclDelegate ?? throw new ArgumentNullException("continuation");
                        CheckToken((short)args[2]!);
                        if (continuation != null) throw new InvalidOperationException();
                        object? state = args[1];
                        var resume = vm.CaptureContinuationScope(() => InvokeDelegate(vm, callback, [state]));
                        if (completed) vm.PostContinuation(resume);
                        else continuation = resume;
                        return true;
                    default: return false;
                }
            }
        }

        private abstract class ValueTaskSourceHandle
        {
            internal abstract SourceStatus Status(ManagedVm vm);
            internal abstract object? Result(ManagedVm vm);
            internal abstract void Register(ManagedVm vm, Action action, object? state, int flags);
            public void RegisterAwait(ManagedVm vm, Action action, bool scheduling, bool flow, object? state) =>
                Register(vm, action, state, (scheduling ? 1 : 0) | (flow ? 2 : 0));

            public virtual GuestTask AsTask(ManagedVm vm, TypeReference type)
            {
                var status = Status(vm);
                if (status != SourceStatus.Pending)
                {
                    using var boundary = new IlMachine.ExceptionBoundary();
                    try { return SuccessfulGuestTask(vm, type, Result(vm)); }
                    catch (Exception ex) when (IlMachine.Catchable(ex))
                    {
                        var failed = new GuestTask(type);
                        Fail(vm, failed, ex, status);
                        return failed;
                    }
                }

                var task = new GuestTask(type);
                Register(vm, () =>
                {
                    using var boundary = new IlMachine.ExceptionBoundary();
                    var settled = Status(vm);
                    object? value;
                    try { value = Result(vm); }
                    catch (Exception ex) when (IlMachine.Catchable(ex))
                    {
                        Fail(vm, task, ex, settled);
                        return;
                    }
                    task.Finish(vm, value, null);
                }, task, 0);
                return task;
            }

            private static void Fail(ManagedVm vm, GuestTask task, Exception exception, SourceStatus status)
            {
                var cause = exception is RestoredGuestException restored ? restored.Cause : exception;
                var failure = cause is GuestException guest ? guest.Value : cause;
                if (status == SourceStatus.Canceled && CancellationError(failure) == null)
                    task.FinishCanceled(vm, new CancellationToken(true));
                else
                    task.Finish(vm, null, failure, status == SourceStatus.Canceled);
            }
        }

        private sealed class GuestValueTaskSource(TypeReference contract, object source, short token) : ValueTaskSourceHandle
        {
            private TypeReference EnumType(string name) => new(SourceNamespace, name, contract.Module, contract.Module.TypeSystem.CoreLibrary, true);

            internal override SourceStatus Status(ManagedVm vm)
            {
                var method = KeyMethod(contract, "GetStatus", EnumType("ValueTaskSourceStatus"), contract.Module.TypeSystem.Int16);
                return (SourceStatus)Convert.ToInt32(vm.Call(method, GenericContext.Empty, source, [token], true));
            }

            internal override object? Result(ManagedVm vm)
            {
                var system = contract.Module.TypeSystem;
                var result = contract is GenericInstanceType generic ? generic.GenericArguments[0] : system.Void;
                var method = KeyMethod(contract, "GetResult", result, system.Int16);
                return vm.Call(method, GenericContext.Empty, source, [token], true);
            }

            internal override void Register(ManagedVm vm, Action action, object? state, int flags)
            {
                var system = contract.Module.TypeSystem;
                var callbackType = MakeContract(system.Object, "System", "Action`1");
                var method = KeyMethod(contract, "OnCompleted", system.Void, callbackType);
                method.Parameters.Add(new ParameterDefinition(system.Object));
                method.Parameters.Add(new ParameterDefinition(system.Int16));
                method.Parameters.Add(new ParameterDefinition(EnumType("ValueTaskSourceOnCompletedFlags")));
                Action<object?> invoke;
                if (state is GuestTask bridge)
                {
                    Action? complete = vm.CaptureContinuationScope(action);
                    invoke = supplied =>
                    {
                        if (!ReferenceEquals(supplied, bridge) || complete == null)
                            throw new ArgumentOutOfRangeException("state");
                        var run = complete;
                        complete = null;
                        run();
                    };
                }
                else
                {
                    if (state == null)
                    {
                        var actionType = new TypeReference("System", "Action", contract.Module, system.CoreLibrary);
                        var registration = new RuntimeAwaitRegistration(null, actionType);
                        registration.Set(vm.CaptureContinuationScope(action));
                        state = registration.Callback;
                    }
                    invoke = supplied =>
                    {
                        if (supplied is not BclDelegate callback || !CapabilityType(callback.Type, "System.Action"))
                            throw new ArgumentOutOfRangeException("state");
                        InvokeDelegate(vm, callback, []);
                    };
                }
                var continuation = new BclDelegate(callbackType, new Invocation(null, null, SourceContinuation: invoke));
                vm.Call(method, GenericContext.Empty, source, [continuation, state, token, flags], true);
            }
        }
    }
}
