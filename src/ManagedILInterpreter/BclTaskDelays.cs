using Mono.Cecil;

namespace ManagedILInterpreter;

internal partial class ManagedVm
{
    // The host timer only wakes the session. The guest callback runs during RunPendingWork.
    internal HostTaskWork StartGuestTimer(long milliseconds, Action elapsed)
    {
        CheckHostTaskLimit();
        var stop = new CancellationTokenSource();
        var pending = Task.Delay(TimeSpan.FromMilliseconds(milliseconds), stop.Token);
        var timer = new HostTaskWork(pending,
            () => { stop.Dispose(); elapsed(); },
            () => { stop.Cancel(); stop.Dispose(); });
        // Even a zero due time belongs to a later turn.
        hostTasks.Add(timer);
        SignalWork();
        return timer;
    }

    internal void StopGuestTimer(HostTaskWork? timer)
    {
        if (timer != null && hostTasks.Remove(timer)) timer.Abandon();
    }
}

internal static partial class ManagedBcl
{
    private const string TimeProviderName = "System.TimeProvider";

    private static bool IsSystemTimeProviderGetter(MethodReference method) =>
        method.Name == "get_System" && !method.HasThis && !method.ExplicitThis && method.Parameters.Count == 0 &&
        !method.HasGenericParameters && method is not MethodSpecification && method.CallingConvention == MethodCallingConvention.Default &&
        CapabilityType(method.DeclaringType, TimeProviderName) && CapabilityType(method.ReturnType, TimeProviderName);

    private static bool IsDelaySignature(MethodReference method)
    {
        var p = method.Parameters;
        if (p.Count is < 1 or > 3 || method.HasGenericParameters || method is MethodSpecification ||
            method.CallingConvention != MethodCallingConvention.Default || !CapabilityType(method.ReturnType, TaskName))
            return false;
        bool span = CapabilityType(p[0].ParameterType, "System.TimeSpan");
        if (!span && !CapabilityType(p[0].ParameterType, "System.Int32")) return false;
        return p.Count == 1 || p.Count == 2 && IsCancellationToken(p[1].ParameterType) ||
            span && CapabilityType(p[1].ParameterType, TimeProviderName) && (p.Count == 2 || IsCancellationToken(p[2].ParameterType));
    }

    private static long TimerMilliseconds(object value)
    {
        long milliseconds = value is TimeSpan span ? (long)span.TotalMilliseconds : (int)value;
        if (milliseconds is < Timeout.Infinite or > uint.MaxValue - 1L)
            throw new ArgumentOutOfRangeException(value is TimeSpan ? "delay" : "millisecondsDelay");
        return milliseconds;
    }

    private static GuestTask DelayTask(ManagedVm vm, MethodReference method, object?[] args)
    {
        long milliseconds = TimerMilliseconds(args[0]!);
        if (args.Length >= 2 && CapabilityType(method.Parameters[1].ParameterType, TimeProviderName))
        {
            ArgumentNullException.ThrowIfNull(args[1], "timeProvider");
            if (args[1] is not TaskService) throw new NotSupportedException("This session uses the system time provider.");
        }
        object token = IsCancellationToken(method.Parameters[^1].ParameterType) ? args[^1]! : CancellationToken.None;
        bool canceled = CancellationRequested(token);
        if (!canceled && milliseconds == 0) return CompletedGuestTask(vm, method.ReturnType);

        var task = new GuestTask(method.ReturnType, inlineAwaiters: true);
        if (canceled)
        {
            task.FinishCanceled(vm, token);
            return task;
        }

        HostTaskWork? timer = null;
        GuestCancellationRegistration registration = default;
        if (token is GuestCancellationToken guest)
        {
            registration = guest.Source.AddCallback(new GuestCancellationCallback(active =>
            {
                active.StopGuestTimer(timer);
                task.CancelDelay(active, token);
            }));
        }
        if (milliseconds != Timeout.Infinite)
        {
            try
            {
                timer = vm.StartGuestTimer(milliseconds, () =>
                {
                    registration.Unregister();
                    task.Finish(vm, null, null);
                });
            }
            catch
            {
                registration.Unregister();
                throw;
            }
        }
        return task;
    }
}
