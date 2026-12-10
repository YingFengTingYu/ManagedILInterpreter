using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal void ResumeRuntimeAsync(Action resume)
        {
            // A resumed IL frame enters from the session scheduler without passing through Call.
            RunTaskContinuation(() =>
            {
                CheckInlineAwaitStack();
                depth++;
                try { resume(); }
                finally { depth--; }
            });
        }
    }

    internal static partial class IlMachine
    {
        private sealed partial class Frame
        {
            private sealed class RuntimeAsyncState(ManagedBcl.RuntimeAsyncPromise promise, TypeReference? resultType)
            {
                internal ManagedBcl.RuntimeAsyncPromise Promise { get; } = promise;
                internal TypeReference? ResultType { get; } = resultType;
                internal ManagedBcl.RuntimeAwait? Pending;
            }

            private RuntimeAsyncState? runtimeAsync;

            internal object StartRuntimeAsync()
            {
                if (Vm.Bindings != null)
                    throw Vm.FrameworkFailure(Method, IlExecutionKind.Unimplemented, "runtime async frame integration");
                Vm.CheckInlineAwaitStack();
                var declared = Vm.ResolveType(Method.ReturnType, generics);
                if (!ManagedBcl.IsRuntimeAsyncReturn(declared, out var resultType))
                {
                    throw new VmFaultException($"Invalid runtime async return type '{declared.FullName}'.");
                }
                var promise = ManagedBcl.CreateRuntimeAsyncPromise(Vm, declared);
                runtimeAsync = new RuntimeAsyncState(promise, resultType);
                AdvanceRuntimeAsync(null);
                return promise.Value;
            }

            private void AdvanceRuntimeAsync(ManagedBcl.RuntimeAwait? resumed)
            {
                var state = runtimeAsync!;
                object? completion = null;
                object? failure = null;
                // A throw in this body faults its task. The caller can observe it when awaiting the task.
                using (new ExceptionBoundary())
                {
                    try { completion = Run(resumed); }
                    catch (Exception error) when (Catchable(error))
                    {
                        failure = error is GuestException guest ? guest.Value : error;
                    }
                }
                if (failure != null)
                {
                    state.Promise.SetException(failure);
                }
                else if (state.Pending is { } wait)
                {
                    // The frame has detached from the old hook before the producer receives its callback.
                    // A custom awaiter may invoke this callback before Register returns.
                    try
                    {
                        wait.Register(state.Promise, () => Vm.ResumeRuntimeAsync(() =>
                        {
                            if (ReferenceEquals(state.Pending, wait))
                            {
                                state.Pending = null;
                                finished = false;
                                AdvanceRuntimeAsync(wait);
                            }
                        }));
                    }
                    catch
                    {
                        state.Pending = null;
                        throw;
                    }
                }
                else
                {
                    state.Promise.SetResult(completion);
                }
            }

            private void AwaitRuntimeCall(MethodReference method)
            {
                var wait = ManagedBcl.PrepareRuntimeAwait(Vm, Vm.CloseForBinding(method, generics), Pop());
                if (wait.Ready)
                {
                    ReadAwaitResult(wait);
                    return;
                }
                PrepareAsyncSuspension();
                runtimeAsync!.Pending = wait;
                finished = true;
            }

            private void ReadAwaitResult(ManagedBcl.RuntimeAwait wait)
            {
                var value = wait.ReadResult();
                if (wait.ReturnsValue)
                {
                    Load(value, Vm.ResultType((MethodReference)current.Operand, generics));
                }
            }
        }
    }
}
