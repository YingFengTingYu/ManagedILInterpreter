using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private sealed record Callback(VmFunction Function, object? Context, bool Timer);
    private sealed class GuestThreadState(GuestObject thread)
    {
        internal GuestObject Thread { get; } = thread;
        internal bool IsBackground;
        internal bool Started;
    }

    private static VmPointer ThreadToken(GuestObject thread) => new(new GuestThreadState(thread), 0, 0,
        (_, _, _) => throw new VmFaultException("Opaque guest thread handle."));
    private readonly Dictionary<VmPointer, long> timers = [];
    private sealed class GuestEvent(bool manualReset, bool signaled)
    {
        internal bool ManualReset { get; } = manualReset;
        internal bool Signaled { get; set; } = signaled;
        internal bool Closed { get; set; }
    }

    private int nextThreadId = 1;
    private long clockTicks;
    private int? dispatchClockSamples;
    private long VirtualTicks => checked(clockTicks + Vm.TotalInstructions);
    internal override bool HasTimers => timers.Count != 0;

    internal override bool FireNextTimer()
    {
        if (timers.Count == 0) return false;
        var next = timers.MinBy(item => item.Value);
        timers.Remove(next.Key);
        clockTicks = Math.Max(clockTicks, next.Value - Vm.TotalInstructions);
        Dispatch(next.Key);
        return true;
    }

    private void Dispatch(VmPointer token)
    {
        var callback = (Callback)token.Owner;
        int? savedClock = dispatchClockSamples;
        dispatchClockSamples = callback.Timer ? null : 0;
        try
        {
            Vm.Call(callback.Function.Method, callback.Function.Generics, null,
                [(nint)0, callback.Context, token], reflectedDefinition: callback.Function.Definition);
        }
        finally { dispatchClockSamples = savedClock; }
    }

    private bool TryScheduling(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Int32 System.Threading.Thread::GetApartmentState(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (((VmReference)Field(args[0], "_ptr")!).Value is not GuestObject threadObject ||
                    threadObject.Type.FullName != "System.Threading.Thread") throw new VmFaultException("Invalid guest thread.");
                result = 2; // ApartmentState.Unknown. The session owns no COM apartment.
                return true;
            case "System.Void System.Threading.Thread::SetWaitSleepJoinState(System.Threading.ThreadHandle)":
            case "System.Void System.Threading.Thread::ClearWaitSleepJoinState(System.Threading.ThreadHandle)":
            case "System.Void System.Threading.Thread::CheckForPendingInterrupt(System.Threading.ThreadHandle)":
                if (currentThread == null || !ReferenceEquals(Field(args[0], "_ptr"), Field(currentThread, "_DONT_USE_InternalThread")))
                    throw new VmFaultException("Expected the current guest thread handle.");
                return true;
            case "System.UInt32 Interop/Kernel32::WaitForMultipleObjectsEx(System.UInt32,System.IntPtr,Interop/BOOL,System.UInt32,Interop/BOOL)":
                if (!Equals(args[0], 1u)) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "multiple guest wait handles");
                if (args[1] is not VmReference { Value: VmPointer { Owner: GuestEvent { Closed: false } waitEvent } })
                    throw new VmFaultException("Invalid guest event wait handle.");
                uint timeout = (uint)args[3]!;
                if (waitEvent.Signaled)
                {
                    if (!waitEvent.ManualReset) waitEvent.Signaled = false;
                    result = 0u;
                }
                else if (timeout != uint.MaxValue)
                {
                    clockTicks = checked(clockTicks + timeout * TimeSpan.TicksPerMillisecond);
                    result = 258u; // WAIT_TIMEOUT
                }
                else throw new PlatformNotSupportedException("An indefinite wait would block the only guest thread.");
                return true;
            case "Interop/BOOL System.Threading.Thread::YieldInternal()":
                // No second guest thread is eligible to run at a synchronous yield.
                result = Vm.ConvertValue(0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Void System.Threading.Thread::SleepInternal(System.Int32)":
                if (args[0] is not int milliseconds || milliseconds < -1) throw new ArgumentOutOfRangeException("millisecondsTimeout");
                if (milliseconds != 0) throw new PlatformNotSupportedException("Blocking the only guest thread is unsupported.");
                return true;
            case "System.Void System.Threading.Thread::Initialize(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var thread = (GuestObject)((VmReference)Field(args[0], "_ptr")!).Value!;
                var threadType = method.DeclaringType;
                thread.Fields[threadType.Fields.Single(f => f.Name == "_DONT_USE_InternalThread")] = ThreadToken(thread);
                thread.Fields[threadType.Fields.Single(f => f.Name == "_managedThreadId")] = checked(++nextThreadId);
                return true;
            case "System.Void System.Threading.Thread::SetIsBackground(System.Threading.ThreadHandle,Interop/BOOL)":
            case "Interop/BOOL System.Threading.Thread::GetIsBackground(System.Threading.ThreadHandle)":
                if (Field(args[0], "_ptr") is not VmPointer { Owner: GuestThreadState threadState })
                    throw new VmFaultException("Invalid guest thread handle.");
                if (args.Length == 2) threadState.IsBackground = Convert.ToInt32(((GuestEnum)args[1]!).Value) != 0;
                else result = Vm.ConvertValue(threadState.IsBackground ? 1 : 0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Void System.Threading.Thread::<InformThreadNameChange>g____PInvoke|31_0(System.Threading.ThreadHandle,System.UInt16*,System.Int32)":
                if (Field(args[0], "_ptr") is not VmPointer { Owner: GuestThreadState })
                    throw new VmFaultException("Invalid guest thread handle.");
                // Thread.Name itself has already updated the managed state.
                return true;
            case "Interop/BOOL System.Threading.Thread::StartInternal(System.Threading.ThreadHandle,System.Int32,System.Int32,Interop/BOOL,System.Char*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (Field(args[0], "_ptr") is VmPointer { Owner: GuestThreadState worker } &&
                    IlMachine.CallerMethod(Vm, 3) is { FullName: "System.Void System.Threading.Tasks.ThreadPoolTaskScheduler::QueueTask(System.Threading.Tasks.Task)" } scheduler &&
                    Vm.Assemblies.IsFrameworkImage(scheduler.Module))
                {
                    if (worker.Started) throw new System.Threading.ThreadStateException();
                    var startCallback = method.DeclaringType.Methods.Single(m => m.Name == "StartCallback" && m.IsStatic && m.Parameters.Count == 1);
                    var threadRef = new VmReference(() => worker.Thread, _ => throw new VmFaultException("Read-only guest thread callback."),
                        method.DeclaringType, worker, readOnly: true);
                    Vm.PostContinuation(() => Vm.Call(startCallback, GenericContext.Empty, null, [threadRef], reflectedDefinition: startCallback));
                    worker.Started = true;
                    result = Vm.ConvertValue(1, method.ReturnType, GenericContext.Empty);
                    return true;
                }
                Vm.Trace(IlExecutionKind.Denied, method, "session has one logical thread");
                var exception = Vm.Assemblies.CoreType("System.PlatformNotSupportedException");
                var ctor = exception.Methods.Single(m => m.IsConstructor && !m.IsStatic && !m.HasParameters);
                throw new GuestException(Vm.NewObject(ctor, GenericContext.Empty, [])!);
            case "System.IntPtr Interop/Kernel32::<CreateEventEx>g____PInvoke|82_0(System.IntPtr,System.UInt16*,System.UInt32,System.UInt32)":
                if (!Equals(args[0], (nint)0) || args[1] != null && !Equals(args[1], (nint)0))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "only anonymous guest events are available");
                var flags = (uint)args[2]!;
                if ((flags & ~3u) != 0) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "unsupported event flags");
                var state = new GuestEvent((flags & 1) != 0, (flags & 2) != 0);
                result = new VmPointer(state, 0, 0, (_, _, _) => throw new VmFaultException("Opaque guest event."));
                lastSystemError = 0;
                return true;
            case "System.Int32 Interop/Kernel32::<SetEvent>g____PInvoke|80_0(System.IntPtr)":
            case "System.Int32 Interop/Kernel32::<ResetEvent>g____PInvoke|81_0(System.IntPtr)":
                if (args[0] is not VmPointer { Owner: GuestEvent { Closed: false } ev }) { lastSystemError = 6; result = 0; return true; }
                ev.Signaled = method.Name.StartsWith("<SetEvent>", StringComparison.Ordinal);
                result = 1;
                return true;
            case "System.Int32 Interop/Kernel32::<CloseHandle>g____PInvoke|49_0(System.IntPtr)":
                if (args[0] is not VmPointer { Owner: GuestEvent { Closed: false } liveEvent })
                { lastSystemError = 6; result = 0; return true; }
                liveEvent.Closed = true;
                result = 1;
                return true;
            case "System.UInt32 Interop/Kernel32::<GetCurrentProcessorNumberEx>g____PInvoke|315_0(Interop/Kernel32/PROCESSOR_NUMBER*)":
                ((VmReference)args[0]!).Value = Vm.Default(((PointerType)method.Parameters[0].ParameterType).ElementType, GenericContext.Empty);
                result = 0u;
                return true;
            case "Interop/BOOL Interop/Kernel32::QueryPerformanceFrequency(System.Int64*)":
                ((VmReference)args[0]!).Value = TimeSpan.TicksPerSecond;
                result = Vm.ConvertValue(1, method.ReturnType, GenericContext.Empty);
                return true;
            case "Interop/BOOL Interop/Kernel32::QueryPerformanceCounter(System.Int64*)":
                ((VmReference)args[0]!).Value = VirtualTicks;
                result = Vm.ConvertValue(1, method.ReturnType, GenericContext.Empty);
                return true;
            case "Interop/BOOL Interop/Kernel32::QueryUnbiasedInterruptTime(System.UInt64*)":
                long ticks = VirtualTicks;
                if (dispatchClockSamples is int samples &&
                    IlMachine.CallerMethod(Vm, 2)?.FullName == "System.Threading.ThreadPoolWorkQueue/DispatchResult System.Threading.ThreadPoolWorkQueue::Dispatch()")
                {
                    // CoreLib measures a 30 ms Windows worker quantum with this clock. The
                    // VM grants one work item per worker dispatch to bound each host pump.
                    ticks = checked(ticks + samples * (30L * TimeSpan.TicksPerMillisecond));
                    dispatchClockSamples = samples + 1;
                }
                ((VmReference)args[0]!).Value = (ulong)ticks;
                result = Vm.ConvertValue(1, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.IntPtr Interop/Kernel32::CreateThreadpoolTimer(method System.Void *(System.Void*,System.Void*,System.Void*),System.IntPtr,System.IntPtr)":
            case "System.IntPtr Interop/Kernel32::CreateThreadpoolWork(method System.Void *(System.IntPtr,System.IntPtr,System.IntPtr),System.IntPtr,System.IntPtr)":
                if (args[0] is not VmFunction { Method.HasThis: false } function ||
                    !Vm.Assemblies.IsFrameworkImage(function.Method.Module) || !Equals(args[2], (nint)0))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "expected framework callback and default callback environment");
                var callback = new Callback(function, args[1], method.Name == "CreateThreadpoolTimer");
                result = new VmPointer(callback, 0, 0, (_, _, _) => throw new VmFaultException("Opaque scheduler handle."));
                return true;
            case "System.Void Interop/Kernel32::SubmitThreadpoolWork(System.IntPtr)":
                if (args[0] is not VmPointer { Owner: Callback { Timer: false } } work)
                    throw new VmFaultException("Invalid guest work handle.");
                Vm.PostContinuation(() => Dispatch(work));
                return true;
            case "System.Void Interop/Kernel32::CloseThreadpoolWork(System.IntPtr)":
                if (args[0] is not VmPointer { Owner: Callback { Timer: false } })
                    throw new VmFaultException("Invalid guest work handle.");
                return true;
            case "System.IntPtr Interop/Kernel32::SetThreadpoolTimer(System.IntPtr,System.Int64*,System.UInt32,System.UInt32)":
                if (args[0] is not VmPointer { Owner: Callback { Timer: true } } timer)
                    throw new VmFaultException("Invalid guest timer handle.");
                if (!Equals(args[2], 0u) || !Equals(args[3], 0u))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "periodic or coalesced native timers");
                if (args[1] is VmReference { Value: long due } && due <= 0)
                {
                    if (!timers.ContainsKey(timer) && timers.Count >= 4096) throw new VmLimitException("Too many guest timers.");
                    timers[timer] = checked(VirtualTicks - due);
                    Vm.SignalWork();
                }
                else if (args[1] == null || Equals(args[1], (nint)0)) timers.Remove(timer);
                else throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "absolute native timer deadline");
                result = (nint)0;
                return true;
            default: return false;
        }
    }
}
