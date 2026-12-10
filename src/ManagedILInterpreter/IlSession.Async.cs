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
            if (vm.TryReadTask(task, out var result)) return ExportResult(vm, resultType, result);
            ready = vm.WhenWorkAvailable();
        }

        while (true)
        {
            await ready.WaitAsync(cancellationToken);
            // A timer turn lets browser input, rendering and other sessions make progress.
            await Task.Delay(1, cancellationToken);
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Runtime != vm) throw new InvalidOperationException("The package was replaced during the async call.");
                if (vm.TryReadTask(task, out var result)) return ExportResult(vm, resultType, result);
                vm.RunPendingWork(DefaultWorkBatchSize);
                if (vm.TryReadTask(task, out result)) return ExportResult(vm, resultType, result);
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
    internal bool TryReadTask(object? task, out object? result)
    {
        if (Bindings == null) return ManagedBcl.TryReadBoundaryTask(this, task, out result);
        if (task is not GuestObject instance) throw new VmFaultException("Expected an interpreted task instance.");

        object? InvokeGetter(GuestObject receiver, string name)
        {
            foreach (var (owner, definition) in Ancestors(receiver.Type))
            {
                var method = definition.Methods.FirstOrDefault(m => m.Name == name && m.HasThis && !m.HasParameters && !m.HasGenericParameters);
                if (method == null) continue;
                var site = new MethodReference(name, method.ReturnType, owner) { HasThis = true };
                return Call(site, GenericContext.Empty, receiver, [], reflectedDefinition: method);
            }
            throw new VmFaultException($"Missing task member '{receiver.Type}::{name}'.");
        }

        result = null;
        if (!(bool)InvokeGetter(instance, "get_IsCompleted")!) return false;
        var awaiter = (GuestObject)InvokeGetter(instance, "GetAwaiter")!;
        try { result = InvokeGetter(awaiter, "GetResult"); }
        catch (GuestException error) when (error.Value is GuestObject guest &&
            ReferenceEquals(guest.Type, Assemblies.CoreType("System.InvalidOperationException")))
        {
            // Preserve the public Task entry boundary for this framework exception.
            var translated = new InvalidOperationException(error.Message);
            if (IlSession.GetGuestStackTrace(error) is { } trace) IlSession.RecordGuestStackTrace(translated, trace);
            throw translated;
        }
        return true;
    }

    private TaskCompletionSource? workAvailable;

    internal Task WhenWorkAvailable()
    {
        if (continuations.Count != 0 || Bindings?.HasTimers == true) return Task.CompletedTask;
        var signal = (workAvailable ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        return hostTasks.Count == 0 ? signal : Task.WhenAny(hostTasks.Select(work => work.Pending).Append(signal));
    }

    internal void SignalWork()
    {
        workAvailable?.TrySetResult();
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
            ExceptionDispatchInfo.Throw(error.Cause);
        }
        return true;
    }
}
