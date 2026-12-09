using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed record HostTaskWork(Task Pending, Action Complete, Action Abandon);

    internal partial class ManagedVm
    {
        private readonly List<HostTaskWork> hostTasks = [];

        internal void CheckHostTaskLimit()
        {
            int pending = hostTasks.Count;
#if MANAGEDIL_FRAME_TIMER_PROBE
            pending += frameTimers.Count;
#endif
            if (pending >= 256)
            {
                throw new VmLimitException("Too many pending mod host operations.");
            }
        }

        internal void TrackHostTask(HostTaskWork work)
        {
            if (work.Pending.IsCompleted)
            {
                work.Complete();
            }
            else
            {
                hostTasks.Add(work);
                SignalWork();
            }
        }

        private bool SettleHostTask()
        {
            // Native operations only complete their CLR tasks. The VM alone projects guest values,
            // settles guest tasks, and runs continuations while holding its normal interpreter lock.
            for (int i = 0; i < hostTasks.Count; i++)
            {
                var work = hostTasks[i];
                if (work.Pending.IsCompleted)
                {
                    Tick();
                    hostTasks.RemoveAt(i);
                    WithoutHostCalls(work.Complete);
                    return true;
                }
            }
            return false;
        }

        private void CloseHostTasks()
        {
            foreach (var work in hostTasks)
            {
                work.Abandon();
            }
            hostTasks.Clear();
#if MANAGEDIL_FRAME_TIMER_PROBE
            frameTimers.Clear();
#endif
        }
    }

    internal static partial class ManagedBcl
    {
        private sealed record HostTaskResult(Task Pending, Func<object?> Project, Action? Discard = null);

        internal static object HostTask<T>(ManagedVm vm, TypeReference resultType, object? guestCancellationToken,
            Func<CancellationToken, ValueTask<T>> start, Func<T, object?> project, Action<T>? discard = null, Action? release = null) =>
            StartHostTask(vm, resultType, guestCancellationToken, cancellation =>
            {
                var pending = start(cancellation).AsTask();
                return new HostTaskResult(pending, () => ProjectHostResult(pending, project, discard), DiscardHostResult(pending, discard));
            }, release);

        internal static object HostTask(ManagedVm vm, TypeReference resultType, object? guestCancellationToken,
            Func<CancellationToken, ValueTask> start, Action? release = null) =>
            StartHostTask(vm, resultType, guestCancellationToken,
                cancellation => new HostTaskResult(start(cancellation).AsTask(), static () => null), release);

        private static object? ProjectHostResult<T>(Task<T> pending, Func<T, object?> project, Action<T>? discard)
        {
            var value = pending.GetAwaiter().GetResult();
            try
            {
                return project(value);
            }
            catch
            {
                discard?.Invoke(value);
                throw;
            }
        }

        // The cleanup closure may outlive the VM. Keep it separate from the guest result projector.
        private static Action? DiscardHostResult<T>(Task<T> pending, Action<T>? discard) =>
            discard == null ? null : () => discard(pending.GetAwaiter().GetResult());

        private static object StartHostTask(ManagedVm vm, TypeReference type, object? guestToken,
            Func<CancellationToken, HostTaskResult> start, Action? release)
        {
            var isValueTask = OpenName(type) is ValueTaskName or ValueTaskName + "`1";
            var task = new GuestTask(isValueTask ? TaskType(type) : type);
            CancellationTokenSource? cancellation = null;
            GuestCancellationRegistration registration = default;
            HostTaskResult result;
            CancellationToken operationToken;
            try
            {
                vm.CheckHostTaskLimit();
                cancellation = guestToken is CancellationToken { CanBeCanceled: true } native
                    ? CancellationTokenSource.CreateLinkedTokenSource(native) : new CancellationTokenSource();
                if (guestToken is GuestCancellationToken guest)
                {
                    if (guest.Source.IsCancellationRequested)
                    {
                        cancellation.Cancel();
                    }
                    else
                    {
                        registration = RegisterHostCancellation(guest.Source, cancellation);
                    }
                }
                operationToken = cancellation.Token;
                result = start(operationToken);
            }
            catch
            {
                registration.Unregister();
                cancellation?.Dispose();
                release?.Invoke();
                throw;
            }

            void Complete()
            {
                object? value = null;
                Exception? fault = null;
                try
                {
                    if (result.Pending.Status != TaskStatus.RanToCompletion)
                    {
                        result.Pending.GetAwaiter().GetResult();
                    }
                    value = result.Project();
                }
                catch (Exception error) when (IlMachine.Catchable(error))
                {
                    fault = error;
                }
                finally
                {
                    registration.Unregister();
                    cancellation.Dispose();
                    release?.Invoke();
                }

                // A ValueTask source can surface its cancellation as a fault when converted to Task.
                if (fault is OperationCanceledException canceled && (result.Pending.IsCanceled ||
                    operationToken.IsCancellationRequested && canceled.CancellationToken == operationToken))
                {
                    task.FinishCanceled(vm, guestToken != null && CancellationRequested(guestToken) ? guestToken : canceled.CancellationToken);
                }
                else
                {
                    task.Finish(vm, value, fault);
                }
            }

            void Abandon()
            {
                registration.Unregister();
                try
                {
                    if (!result.Pending.IsCompleted)
                    {
                        cancellation.Cancel();
                    }
                }
                finally
                {
                    _ = AbandonHostTask(result.Pending, result.Discard, cancellation);
                    release?.Invoke();
                }
            }

            vm.TrackHostTask(new HostTaskWork(result.Pending, Complete, Abandon));
            return isValueTask ? new GuestAwaitable(type, task, null) : task;
        }

        private static GuestCancellationRegistration RegisterHostCancellation(GuestCancellationSource source,
            CancellationTokenSource cancellation) => source.AddCallback(new GuestCancellationCallback(_ => cancellation.Cancel()));

        private static async Task AbandonHostTask(Task pending, Action? discard, CancellationTokenSource cancellation)
        {
            try
            {
                await pending.ConfigureAwait(false);
                discard?.Invoke();
            }
            catch (Exception error) when (IlMachine.Catchable(error))
            {
                // The operation's native failure still needs to be observed after the VM retires.
            }
            finally
            {
                cancellation.Dispose();
            }
        }
    }
}
