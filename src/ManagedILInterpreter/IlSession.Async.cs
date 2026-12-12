using System.Runtime.ExceptionServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

public sealed partial class IlSession
{
    /// <summary>Invokes a static Task or Task&lt;T&gt; entry and advances its session between host event-loop turns.
    /// Pass void or T for resultType. Cancellation stops the host wait.</summary>
    public async Task<object?> InvokeStaticAsync(string typeName, string methodName, Type resultType,
        Type[] parameterTypes, object?[] arguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ManagedVm vm;
        object? task;
        Task ready;
        lock (gate)
        {
            vm = Runtime;
            task = InvokeMember(vm, EntryType(typeName), null, methodName, resultType, parameterTypes, arguments, awaitTask: true);
            if (ManagedBcl.TryReadBoundaryTask(vm, task, out var result)) return ExportResult(vm, resultType, result);
            ready = vm.WhenWorkAvailable();
        }

        while (true)
        {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
            await PortableTaskWait.WaitAsync(ready, cancellationToken);
#else
            await ready.WaitAsync(cancellationToken);
#endif
            // A timer turn lets browser input, rendering and other sessions make progress.
            await Task.Delay(1, cancellationToken);
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Runtime != vm) throw new InvalidOperationException("The package was replaced during the async call.");
                if (ManagedBcl.TryReadBoundaryTask(vm, task, out var result)) return ExportResult(vm, resultType, result);
                vm.RunPendingWork(DefaultWorkBatchSize);
                if (ManagedBcl.TryReadBoundaryTask(vm, task, out result)) return ExportResult(vm, resultType, result);
                ready = vm.WhenWorkAvailable();
            }
        }
    }

    private static TypeReference? AsyncResultType(TypeReference type)
    {
        if (!PackageAssemblies.IsFramework(PackageAssemblies.Scope(type))) return null;
        if (type is GenericInstanceType { GenericArguments: [var result] } generic &&
            generic.ElementType.FullName == "System.Threading.Tasks.Task`1") return result;
        return type.FullName == "System.Threading.Tasks.Task" ? type.Module.TypeSystem.Void : null;
    }
}

internal partial class ManagedVm
{
    private TaskCompletionSource<object?>? workAvailable;

    internal Task WhenWorkAvailable()
    {
        if (continuations.Count != 0) return Task.CompletedTask;
#if MANAGEDIL_FRAME_TIMER_PROBE
        // Desktop test only: the async convenience API still has a host Task.
        // A real legacy caller drives RunPendingWork from the game loop instead.
        if (frameTimers.HasPending) return Task.Delay(1);
#endif
        var signal = (workAvailable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        return hostTasks.Count == 0 ? signal : Task.WhenAny(hostTasks.Select(work => work.Pending).Append(signal));
    }

    internal void SignalWork()
    {
        workAvailable?.TrySetResult(null);
        workAvailable = null;
    }
}

internal static partial class ManagedBcl
{
    internal static bool TryReadBoundaryTask(ManagedVm vm, object? value, out object? result)
    {
        var task = value as GuestTask ?? throw new InvalidOperationException("The guest entry did not return a task.");
        result = null;
        if (!task.Completed) return false;
        try { result = task.ReadCompleted(vm, false); }
        catch (RestoredGuestException error)
        {
            vm.PublishExceptionTrace(error.Cause);
            PortableHostGuards.Rethrow(error.Cause);
        }
        return true;
    }
}
