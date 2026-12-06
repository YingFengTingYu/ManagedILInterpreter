using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal void CheckInlineAwaitStack()
        {
            // A registration and its inline callback can each enter several additional interpreter frames.
            if (depth >= limits.MaximumCallDepth / 4 || !HasExecutionStack)
            {
                throw new VmLimitException("Managed mod call depth exceeded.");
            }
        }
    }

    internal static partial class ManagedBcl
    {
        private enum AwaitProducer { None, Framework, Guest }

        private static TypeReference CompilerContract(ModuleDefinition module, string name) =>
            new("System.Runtime.CompilerServices", name, module, module.TypeSystem.CoreLibrary);

        private sealed class GuestAsyncMachine(VmReference state, TypeReference contract)
        {
            public VmReference State { get; } = state;
            public TypeReference Contract { get; } = contract;
            public BclDelegate? Callback { get; set; }
            public AwaitProducer Pending { get; set; }
            public bool WithoutHook { get; set; }
        }

        private sealed partial class GuestTask
        {
            private GuestAsyncMachine? asyncMachine;

            public void Await(ManagedVm vm, GenericInstanceMethod site, VmReference awaiter, VmReference original)
            {
                var machine = asyncMachine;
                if (Completed || machine is { Pending: not AwaitProducer.None })
                {
                    throw new VmFaultException("The async state machine already has a pending await or has completed.");
                }

                bool unsafeAwait = site.Name == "AwaitUnsafeOnCompleted";
                var awaiterContract = CompilerContract(site.Module, unsafeAwait ? "ICriticalNotifyCompletion" : "INotifyCompletion");
                var awaiterType = site.GenericArguments[0];
                var value = awaiter.Value;
                if (!vm.IsGuestAssignable(awaiterType, awaiterContract) || !vm.IsInstance(value, awaiterContract, GenericContext.Empty))
                {
                    throw new VmFaultException($"The awaiter must implement '{awaiterContract.FullName}'.");
                }

                var originalState = original.Value;
                var stateType = site.GenericArguments[1];
                var stateContract = CompilerContract(site.Module, "IAsyncStateMachine");
                if (!vm.IsGuestAssignable(stateType, stateContract) || !vm.IsInstance(originalState, stateContract, GenericContext.Empty))
                {
                    throw new VmFaultException("Expected an async state machine.");
                }

                bool valueState = originalState is GuestObject { IsStruct: true } && IsValueType(vm, stateType);
                if (machine == null)
                {
                    // Copy a struct once, before registration can mutate the awaiter or invoke the callback.
                    var state = valueState ? vm.Copy(originalState) : originalState;
                    var retained = new VmReference(() => state, v => state = v, stateType);
                    asyncMachine = machine = new GuestAsyncMachine(retained, stateContract);
                }
                else if (valueState ? !machine.State.SameLocation(original) : !ReferenceEquals(originalState, machine.State.Value))
                {
                    throw new VmFaultException("A task builder cannot suspend a different async state machine.");
                }

                try
                {
                    if (value is GuestAwaitable builtIn)
                    {
                        machine.Pending = AwaitProducer.Framework;
                        Schedule(vm, builtIn, () => Resume(vm, AwaitProducer.Framework), site.Name == "AwaitOnCompleted");
                        return;
                    }

                    vm.CheckInlineAwaitStack();
                    machine.Pending = AwaitProducer.Guest;
                    machine.WithoutHook = vm.HostCallsSuppressed;
                    var action = new TypeReference("System", "Action", site.Module, site.Module.TypeSystem.CoreLibrary);
                    machine.Callback ??= new BclDelegate(action, new Invocation(this, null, ResumeTask: true));
                    var registration = new MethodReference(unsafeAwait ? "UnsafeOnCompleted" : "OnCompleted",
                        site.Module.TypeSystem.Void, awaiterContract) { HasThis = true };
                    registration.Parameters.Add(new ParameterDefinition(action));
                    using var boundary = new IlMachine.ExceptionBoundary();
                    vm.Call(registration, GenericContext.Empty, awaiter, [machine.Callback], virtualCall: true, constrained: awaiterType);
                }
                catch (Exception error)
                {
                    ClearStateMachine();
                    // Registration failures escape the async method in the CLR. Report them on the active hook.
                    if (IlMachine.Catchable(error))
                    {
                        throw new VmFaultException($"Guest awaiter '{awaiterType.FullName}' failed to register its continuation.", error);
                    }

                    throw;
                }
            }

            public void Resume(ManagedVm vm, AwaitProducer producer)
            {
                if (asyncMachine is not { } machine || machine.Pending != producer)
                {
                    return;
                }

                // The callback can enter again after MoveNext registers another await.
                machine.Pending = AwaitProducer.None;
                try
                {
                    if (producer == AwaitProducer.Guest)
                    {
                        vm.CheckInlineAwaitStack();
                    }

                    if (machine.WithoutHook && !vm.HostCallsSuppressed)
                    {
                        vm.WithoutHostCalls(() => MoveNext(vm, machine.Contract, machine.State));
                    }
                    else
                    {
                        MoveNext(vm, machine.Contract, machine.State);
                    }
                }
                catch
                {
                    ClearStateMachine();
                    throw;
                }
            }

            private void ClearStateMachine() => asyncMachine = null;

            private static bool IsValueType(ManagedVm vm, TypeReference type) => type.IsValueType || vm.FindGuestType(type)?.IsValueType == true;
        }
    }
}
