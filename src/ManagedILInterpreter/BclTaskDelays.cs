using Mono.Cecil;
#if MANAGEDIL_FRAME_TIMER_PROBE
using GuestTimer = ManagedILInterpreter.LegacyHost.FrameTimers.Ticket;
#else
using GuestTimer = ManagedILInterpreter.HostTaskWork;
#endif

namespace ManagedILInterpreter;

internal partial class ManagedVm
{
#if MANAGEDIL_FRAME_TIMER_PROBE
    private static readonly System.Diagnostics.Stopwatch FrameClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly LegacyHost.FrameTimers frameTimers = new(profile.FrameClockMilliseconds ?? (() => FrameClock.ElapsedMilliseconds), 256);

    internal GuestTimer StartGuestTimer(long milliseconds, Action elapsed)
    {
        CheckHostTaskLimit();
        return frameTimers.Schedule(milliseconds, () =>
        {
            Tick();
            WithoutHostCalls(elapsed);
        });
    }

    internal void StopGuestTimer(GuestTimer? timer)
    {
        if (timer != null) frameTimers.Cancel(timer);
    }
#else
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
#endif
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
            PortableHostGuards.ThrowIfNull(args[1], "timeProvider");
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

        GuestTimer? timer = null;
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
