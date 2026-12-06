using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string CancellationSourceName = "System.Threading.CancellationTokenSource";

        internal sealed class GuestCancellationSource(TypeReference type, GuestObject? owner = null) : IFrameworkValue
        {
            public TypeReference Type => type;
            // Tokens retain the original source instance, including guest subclasses.
            internal GuestObject? Owner => owner;
            internal GuestCancellationToken Token => new(this);
            internal bool IsCancellationRequested { get; private set; }
            internal bool Disposed { get; private set; }

            private LinkedList<GuestCancellationCallback>? callbacks;
            private List<GuestCancellationRegistration>? links;
            private Action? stopTimer;

            internal void CancelAfter(ManagedVm vm, long milliseconds)
            {
                CheckOpen();
                if (IsCancellationRequested) return;
                ClearTimer();
                if (milliseconds == Timeout.Infinite) return;
                var timer = vm.StartGuestTimer(milliseconds, () => Cancel(vm, false));
                stopTimer = () => vm.StopGuestTimer(timer);
            }

            private void ClearTimer()
            {
                stopTimer?.Invoke();
                stopTimer = null;
            }

            internal GuestCancellationRegistration AddCallback(GuestCancellationCallback callback)
            {
                if (Disposed)
                {
                    return default;
                }

                callbacks ??= new();
                if (callbacks.Count >= 4096)
                {
                    throw new VmLimitException("Too many callbacks on one mod cancellation source.");
                }

                return new(this, callbacks.AddLast(callback));
            }

            internal void AddLink(GuestCancellationRegistration registration)
            {
                if (registration != default)
                {
                    (links ??= []).Add(registration);
                }
            }

            internal void Dispose()
            {
                if (Disposed)
                {
                    return;
                }

                Disposed = true;
                ClearTimer();
                // Saved registrations can still unregister. A cancellation already
                // running owns the list it detached before invoking its first callback.
                callbacks = null;
                if (links is { } registrations)
                {
                    links = null;
                    foreach (var registration in registrations)
                    {
                        registration.Unregister();
                    }
                }
            }

            internal void CheckOpen()
            {
                if (Disposed)
                {
                    throw new ObjectDisposedException(null, "The CancellationTokenSource has been disposed.");
                }
            }

            internal bool TryReset(ManagedVm vm)
            {
                CheckOpen();
                if (IsCancellationRequested)
                {
                    return false;
                }

                ClearTimer();
                if (callbacks is { } registrations)
                {
                    vm.ChargeBlock(registrations.Count);
                    while (registrations.Last is { } registration)
                    {
                        RemoveCancellationCallback(registration);
                    }
                }
                return true;
            }

            private CancellationFrame? BeginCancellation()
            {
                if (IsCancellationRequested)
                {
                    return null;
                }

                ClearTimer();
                IsCancellationRequested = true;
                return TakeCallbacks();
            }

            private CancellationFrame? TakeCallbacks()
            {
                var pending = callbacks;
                callbacks = null;
                return pending is { Count: > 0 } ? new CancellationFrame(pending) : null;
            }

            internal void Cancel(ManagedVm vm, bool throwOnFirstException)
            {
                CheckOpen();
                if (BeginCancellation() is not { } frame)
                {
                    return;
                }

                RunCallbacks(vm, frame, throwOnFirstException);
            }

            internal object CancelAsync(ManagedVm vm, TypeReference taskType)
            {
                if (Disposed)
                {
                    var faulted = new GuestTask(taskType);
                    faulted.Finish(vm, null, new ObjectDisposedException(owner?.Type.FullName ?? type.FullName,
                        "The CancellationTokenSource has been disposed."));
                    return faulted;
                }
                if (IsCancellationRequested)
                {
                    return CompletedGuestTask(vm, taskType);
                }

                ClearTimer();
                if (callbacks is not { Count: > 0 })
                {
                    IsCancellationRequested = true;
                    return CompletedGuestTask(vm, taskType);
                }

                var task = new GuestTask(taskType, options: TaskCreationOptions.DenyChildAttach);
                vm.PostContinuation(() =>
                {
                    Exception? error = null;
                    using var boundary = new IlMachine.ExceptionBoundary();
                    try
                    {
                        if (TakeCallbacks() is { } frame)
                        {
                            RunCallbacks(vm, frame, false);
                        }
                    }
                    catch (Exception caught) when (IlMachine.Catchable(caught))
                    {
                        error = caught;
                    }
                    task.Finish(vm, null, error);
                });
                IsCancellationRequested = true;
                return task;
            }

            private static void RunCallbacks(ManagedVm vm, CancellationFrame frame, bool throwOnFirstException)
            {
                // Linked sources can form long chains. Preserve the CLR's nested
                // aggregate boundaries and callback ordering with explicit frames.
                var frames = new Stack<CancellationFrame>();
                frames.Push(frame);
                while (frames.TryPeek(out var current))
                {
                    vm.Tick();
                    if (current.Callbacks.Last is not { } next)
                    {
                        frames.Pop();
                        if (current.Errors is { } errors)
                        {
                            var fault = AggregateErrors(vm, null, errors.ToArray());
                            if (frames.TryPeek(out var parent) && (!throwOnFirstException || frames.Count > 1))
                            {
                                parent.Record(fault);
                            }
                            else
                            {
                                throw fault;
                            }
                        }
                        continue;
                    }

                    var callback = RemoveCancellationCallback(next);
                    if (callback.LinkedSource is { } link)
                    {
                        vm.Tick();
                        if (link.BeginCancellation() is { } child)
                        {
                            frames.Push(child);
                        }
                        continue;
                    }

                    if (throwOnFirstException && frames.Count == 1)
                    {
                        callback.Invoke!(vm);
                        continue;
                    }

                    using var boundary = new IlMachine.ExceptionBoundary();
                    try
                    {
                        callback.Invoke!(vm);
                    }
                    catch (Exception error) when (IlMachine.Catchable(error))
                    {
                        current.Record(error is RestoredGuestException restored ? restored.Cause : error);
                    }
                }
            }

            private sealed class CancellationFrame(LinkedList<GuestCancellationCallback> callbacks)
            {
                internal LinkedList<GuestCancellationCallback> Callbacks { get; } = callbacks;
                internal List<Exception>? Errors { get; private set; }
                internal void Record(Exception error) => (Errors ??= []).Add(error);
            }
        }

        private static bool IsCancellationSource(TypeReference type) =>
            CapabilityType(type, CancellationSourceName, "System.Threading");

        private static GuestCancellationSource? CancellationSource(object? target) =>
            (target is GuestObject guest ? guest.FrameworkBase : target) as GuestCancellationSource;

        private static bool IsCancellationSourceApi(MethodReference method)
        {
            if (!method.HasThis)
            {
                return SupportsLinkedCancellationSource(method);
            }

            if (method.Name is "CancelAfter" or ".ctor" && method.Parameters is [{ ParameterType: var duration }])
                return CapabilityType(method.ReturnType, "System.Void") &&
                    (CapabilityType(duration, "System.Int32") || CapabilityType(duration, "System.TimeSpan"));

            bool validReturn = method.Name switch
            {
                ".ctor" or "Cancel" or "Dispose" => CapabilityType(method.ReturnType, "System.Void"),
                "CancelAsync" => method.ReturnType is not TypeSpecification && method.ReturnType.FullName == TaskName &&
                    TaskContractType(method.ReturnType),
                "get_IsCancellationRequested" or "TryReset" => CapabilityType(method.ReturnType, "System.Boolean"),
                "get_Token" => IsCancellationToken(method.ReturnType),
                _ => false
            };
            return validReturn && (method.Parameters.Count == 0 || method.Name is "Cancel" or "Dispose" &&
                method.Parameters is [{ ParameterType: var parameter }] && CapabilityType(parameter, "System.Boolean"));
        }

        private static bool TryCancellationSource(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis)
            {
                return TryCreateLinkedCancellationSource(vm, method, args, out result);
            }
            if (method.Name == ".ctor")
            {
                var derived = target as GuestObject;
                if (!construct && derived == null) return false;
                var created = new GuestCancellationSource(method.DeclaringType, derived);
                if (args.Length == 1)
                {
                    var duration = TimerMilliseconds(args[0]!);
                    if (duration == 0) created.Cancel(vm, false);
                    else created.CancelAfter(vm, duration);
                }
                if (construct) result = created;
                else derived!.FrameworkBase = created;
                return true;
            }
            if (CancellationSource(target) is not { } source)
            {
                return false;
            }

            switch (method.Name)
            {
                case "get_IsCancellationRequested": result = source.IsCancellationRequested; return true;
                case "get_Token": source.CheckOpen(); result = source.Token; return true;
                case "CancelAfter": source.CancelAfter(vm, TimerMilliseconds(args[0]!)); return true;
                case "Cancel": source.Cancel(vm, args is [true]); return true;
                case "CancelAsync": result = source.CancelAsync(vm, method.ReturnType); return true;
                case "TryReset": result = source.TryReset(vm); return true;
                case "Dispose" when args.Length == 0:
                    DisposeCancellationSource(vm, source);
                    return true;
                case "Dispose":
                    if (args is [true])
                    {
                        source.Dispose();
                    }
                    return true;
                default: return false;
            }
        }

        private static void DisposeCancellationSource(ManagedVm vm, GuestCancellationSource source)
        {
            if (source.Owner is not { } guest)
            {
                source.Dispose();
                return;
            }

            var system = source.Type.Module.TypeSystem;
            var dispose = KeyMethod(source.Type, "Dispose", system.Void, system.Boolean);
            vm.Call(dispose, GenericContext.Empty, guest, [true], virtualCall: true);
            if (guest is ManagedVm.FinalizableObject finalizable)
            {
                finalizable.SetRegistration(false);
            }
        }
    }
}
