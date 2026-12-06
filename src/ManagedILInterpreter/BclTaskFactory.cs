using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    private static bool HasFactoryState(TypeReference callback) => OpenName(callback) is "System.Action`1" or "System.Func`2";

    private static bool IsStartNewSignature(MethodReference method)
    {
        var p = method.Parameters;
        if (method.Name != "StartNew" || !method.HasThis || p.Count == 0) return false;
        var callback = p[0].ParameterType;
        bool stateful = HasFactoryState(callback);
        int firstOption = stateful ? 2 : 1;
        if (stateful && (p.Count < 2 || !CapabilityType(p[1].ParameterType, "System.Object"))) return false;
        if (method is GenericInstanceMethod generic)
        {
            if (method.CallingConvention != MethodCallingConvention.Generic || generic.GenericArguments.Count != 1 ||
                generic.ElementMethod.GenericParameters.Count != 1 || method.ReturnType is not GenericInstanceType { GenericArguments: [var result] } task ||
                !TaskContractType(task) || OpenName(task) != TaskName + "`1" ||
                !(result is GenericParameter { Type: GenericParameterType.Method, Position: 0 } || Matches(result, generic.GenericArguments[0])) ||
                callback is not GenericInstanceType func || !ScalarPlatformType(func.ElementType) ||
                OpenName(func) != (stateful ? "System.Func`2" : "System.Func`1") || func.GenericArguments.Count != firstOption ||
                stateful && !CapabilityType(func.GenericArguments[0], "System.Object") || !Matches(func.GenericArguments[^1], result))
                return false;
        }
        else if (method.HasGenericParameters || method.CallingConvention != MethodCallingConvention.Default ||
            !CapabilityType(method.ReturnType, TaskName) || !(stateful
                ? IsFrameworkGeneric(callback, "System.Action`1", method.Module.TypeSystem.Object)
                : CapabilityType(callback, "System.Action"))) return false;

        bool Options(int index) => p[index].ParameterType.FullName == TaskCreationOptionsName && TaskContractType(p[index].ParameterType);
        return (p.Count - firstOption) switch
        {
            0 => true,
            1 => IsCancellationToken(p[firstOption].ParameterType) || Options(firstOption),
            3 => IsCancellationToken(p[firstOption].ParameterType) && Options(firstOption + 1) &&
                p[^1].ParameterType.FullName == Tasks + "TaskScheduler" && TaskContractType(p[^1].ParameterType),
            _ => false
        };
    }

    private static GuestTask StartFactoryTask(ManagedVm vm, MethodReference method, object?[] args)
    {
        var p = method.Parameters;
        var callback = args[0] as BclDelegate ?? throw new ArgumentNullException(method is GenericInstanceMethod ? "function" : "action");
        bool stateful = HasFactoryState(p[0].ParameterType);
        int firstOption = stateful ? 2 : 1;
        object token = CancellationToken.None;
        var options = TaskCreationOptions.None;
        if (args.Length > firstOption)
        {
            if (IsCancellationToken(p[firstOption].ParameterType)) token = args[firstOption]!;
            else options = (TaskCreationOptions)(int)args[firstOption]!;
        }
        if (args.Length == firstOption + 3)
        {
            ArgumentNullException.ThrowIfNull(args[^1], "scheduler");
            if (!ReferenceEquals(args[^1], Services.GetOrCreateValue(vm).Scheduler))
                throw new PlatformNotSupportedException("The session supports the default task scheduler.");
            options = (TaskCreationOptions)(int)args[^2]!;
        }

        const TaskCreationOptions supported = TaskCreationOptions.PreferFairness | TaskCreationOptions.LongRunning |
            TaskCreationOptions.AttachedToParent | TaskCreationOptions.DenyChildAttach | TaskCreationOptions.HideScheduler |
            TaskCreationOptions.RunContinuationsAsynchronously;
        if ((options & ~supported) != 0) throw new ArgumentOutOfRangeException("creationOptions");

        var task = new GuestTask(method.ReturnType, stateful ? args[1] : null, options, inlineAwaiters: true);
        task.AttachToCurrentParent(vm);
        try { ScheduleTask(vm, task, callback, stateful ? [args[1]] : [], token, unwrap: false); }
        catch { task.DetachFromParent(); throw; }
        return task;
    }

    private sealed partial class GuestTask
    {
        private GuestTask? parent;
        private bool observedByParent;
        private AttachedChildren? children;

        private sealed class AttachedChildren
        {
            internal int Pending;
            internal List<GuestTask>? Faulted;
            internal Action? FinishParent;
        }

        internal void AttachToCurrentParent(ManagedVm vm)
        {
            if ((CreationOptions & TaskCreationOptions.AttachedToParent) == 0 ||
                Services.GetOrCreateValue(vm).Executing is not { } current ||
                (current.CreationOptions & TaskCreationOptions.DenyChildAttach) != 0) return;
            var attached = current.children ??= new AttachedChildren();
            if (attached.Pending + (attached.Faulted?.Count ?? 0) >= 4096) throw new VmLimitException("Too many attached guest tasks.");
            ObserveCompletion(child =>
            {
                if (child.Faults.Length != 0) (attached.Faulted ??= []).Add(child);
                else child.parent = null;
                if (--attached.Pending == 0) attached.FinishParent?.Invoke();
            });
            attached.Pending++;
            parent = current;
        }

        // Scheduling failed before the child could become runnable.
        internal void DetachFromParent()
        {
            if (parent?.children is { } attached) attached.Pending--;
            parent = null;
        }

        internal void FinishDelegate(ManagedVm vm, object? value, object? error, bool canceled)
        {
            if (children is not { } attached)
            {
                Finish(vm, value, error, canceled);
                return;
            }
            if (attached.Pending == 0) Settle();
            else
            {
                PendingStatus = TaskStatus.WaitingForChildrenToComplete;
                attached.FinishParent = Settle;
            }

            void Settle()
            {
                children = null;
                List<GuestTaskError>? faults = null;
                if (attached.Faulted is { } failures)
                {
                    // The CLR reports exceptional children in completion order.
                    foreach (var child in failures)
                    {
                        vm.Tick();
                        child.parent = null;
                        if (!child.observedByParent)
                            (faults ??= []).Add(new GuestTaskError(child.GetAggregateException(vm)!, null));
                    }
                }
                if (faults == null) Finish(vm, value, error, canceled);
                else
                {
                    if (!canceled && error != null) faults.Insert(0, new GuestTaskError(error, vm.ExceptionTrace(error)));
                    FinishFaults(vm, faults.ToArray());
                }
            }
        }
    }
}
