using System.Diagnostics;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal partial class ManagedVm
{
    private static readonly Task NeverCompleted = new TaskCompletionSource().Task;

    internal void WaitForGuestTimeout(int milliseconds)
    {
        if (milliseconds == 0) return;
        if (TimeSpan.FromMilliseconds(milliseconds) > limits.MaximumDuration - Stopwatch.GetElapsedTime(started))
            throw new VmLimitException($"The task timeout exceeds the remaining execution budget for '{Name}'.");
        NeverCompleted.Wait(milliseconds);
    }
}

internal static partial class ManagedBcl
{
    private static GuestTask QueueTask(ManagedVm vm, MethodReference method, object?[] args)
    {
        var parameter = method.Parameters[0].ParameterType;
        var callback = args[0] as BclDelegate ?? throw new ArgumentNullException(parameter is GenericInstanceType ? "function" : "action");
        var token = args.Length == 2 ? args[1]! : CancellationToken.None;
        bool unwrap = parameter is GenericInstanceType function && Matches(function.GenericArguments[0], method.ReturnType);
        var task = new GuestTask(method.ReturnType, options: unwrap ? TaskCreationOptions.None : TaskCreationOptions.DenyChildAttach,
            inlineAwaiters: true);
        if (unwrap && CancellationRequested(token))
        {
            task.FinishCanceled(vm, token);
            return task;
        }

        ScheduleTask(vm, task, callback, [], token, unwrap);
        return task;
    }

    private static void ScheduleTask(ManagedVm vm, GuestTask task, BclDelegate callback, object?[] arguments, object token, bool unwrap)
    {
        var scheduled = vm.EnqueueWork(() =>
        {
            task.ScheduledWork = null;
            if (CancellationRequested(token))
            {
                task.FinishCanceled(vm, token);
                return;
            }
            if (!unwrap) task.PendingStatus = TaskStatus.Running;

            object? value;
            try
            {
                using var boundary = new IlMachine.ExceptionBoundary();
                value = InvokeDelegate(vm, callback, arguments);
            }
            catch (Exception error) when (IlMachine.Catchable(error))
            {
                var cause = error is RestoredGuestException restored ? restored.Cause : error;
                var failure = cause is GuestException guest ? guest.Value : cause;
                bool canceled = CancellationError(failure) is { } cancellation &&
                    (unwrap || CancellationRequested(token) && Equals(token, CancellationErrorToken(cancellation)));
                task.Finish(vm, null, failure, canceled);
                return;
            }

            if (!unwrap) task.Finish(vm, CopyTaskResult(vm, task.Type, value), null);
            else if (value == null) task.FinishCanceled(vm, CancellationToken.None);
            else if (value is GuestTask inner)
            {
                if (inner.Completed) task.CopyCompletionFrom(vm, inner);
                else inner.ObserveCompletion(completed => task.CopyCompletionFrom(vm, completed));
            }
            else throw new VmFaultException("Expected a task from a scheduled async delegate.");
        }, preferLocal: true);
        // Only a directly scheduled delegate is eligible for synchronous inlining.
        if (!unwrap)
        {
            task.PendingStatus = TaskStatus.WaitingToRun;
            task.ScheduledWork = scheduled;
        }
    }
}
