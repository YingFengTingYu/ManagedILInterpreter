using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string SemaphoreName = "System.Threading.SemaphoreSlim";

        private sealed class GuestSemaphore(TypeReference type, int initialCount, int maxCount, GuestObject? owner) : IFrameworkValue
        {
            public TypeReference Type => type;
            public int Count { get; private set; } = initialCount;

            private bool disposed;
            private readonly LinkedList<SemaphoreWaiter> waiters = new();

            public GuestTask Wait(ManagedVm vm, TypeReference taskType, object token)
            {
                CheckOpen();
                if (CancellationRequested(token))
                {
                    var canceled = new GuestTask(taskType);
                    canceled.FinishCanceled(vm, token);
                    return canceled;
                }
                if (Count > 0)
                {
                    Count--;
                    return CompletedGuestTask(vm, taskType);
                }
                if (waiters.Count >= 4096)
                {
                    throw new VmLimitException("Too many pending waits on one mod semaphore.");
                }

                var task = new GuestTask(taskType, options: TaskCreationOptions.RunContinuationsAsynchronously);
                var node = new LinkedListNode<SemaphoreWaiter>(new SemaphoreWaiter(task));
                if (token is GuestCancellationToken guest)
                {
                    node.Value.Registration = guest.Source.AddCallback(new GuestCancellationCallback(active =>
                    {
                        waiters.Remove(node);
                        task.FinishCanceled(active, token);
                    }));
                }
                waiters.AddLast(node);
                return task;
            }

            public int Release(ManagedVm vm, int releaseCount)
            {
                CheckOpen();
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(releaseCount);
                if (releaseCount > maxCount - Count)
                {
                    throw new SemaphoreFullException();
                }

                int previousCount = Count;
                int grants = Math.Min(releaseCount, waiters.Count);
                vm.ChargeBlock(grants);
                Count += releaseCount - grants;
                for (int i = 0; i < grants; i++)
                {
                    var waiter = waiters.First!.Value;
                    waiters.RemoveFirst();
                    waiter.Registration.Unregister();
                    waiter.Task.Finish(vm, null, null);
                }
                return previousCount;
            }

            public void Dispose(ManagedVm vm)
            {
                if (owner is not { } guest)
                {
                    Close(vm);
                    return;
                }

                var system = type.Module.TypeSystem;
                var dispose = KeyMethod(type, "Dispose", system.Void, system.Boolean);
                vm.Call(dispose, GenericContext.Empty, guest, [true], virtualCall: true);
                if (guest is ManagedVm.FinalizableObject finalizable)
                {
                    finalizable.SetRegistration(false);
                }
            }

            public void Close(ManagedVm vm)
            {
                vm.ChargeBlock(waiters.Count);
                disposed = true;
                foreach (var waiter in waiters)
                {
                    waiter.Registration.Unregister();
                }
                waiters.Clear();
            }

            private void CheckOpen()
            {
                if (disposed)
                {
                    throw new ObjectDisposedException(owner?.Type.FullName ?? type.FullName);
                }
            }

            private sealed class SemaphoreWaiter(GuestTask task)
            {
                internal GuestTask Task { get; } = task;
                internal GuestCancellationRegistration Registration;
            }
        }

        internal static bool IsSemaphoreApi(MethodReference method)
        {
            if (!CapabilityType(method.DeclaringType, SemaphoreName, "System.Threading") ||
                !method.HasThis || !CancellationSignature(method))
            {
                return false;
            }

            var parameters = method.Parameters;
            bool Int32(TypeReference value) => CapabilityType(value, "System.Int32");
            bool NoArgsOrInt32() => parameters.Count == 0 || parameters is [{ ParameterType: var count }] && Int32(count);
            bool ReturnsVoid() => CapabilityType(method.ReturnType, "System.Void");
            return method.Name switch
            {
                ".ctor" => ReturnsVoid() && parameters.Count is 1 or 2 && parameters.All(p => Int32(p.ParameterType)),
                "get_CurrentCount" => Int32(method.ReturnType) && parameters.Count == 0,
                "Release" => Int32(method.ReturnType) && NoArgsOrInt32(),
                "WaitAsync" => method.ReturnType is not TypeSpecification && method.ReturnType.FullName == TaskName &&
                    TaskContractType(method.ReturnType) && (parameters.Count == 0 ||
                        parameters is [{ ParameterType: var token }] && IsCancellationToken(token)),
                "Dispose" => ReturnsVoid() && (parameters.Count == 0 ||
                    parameters is [{ ParameterType: var disposing }] && CapabilityType(disposing, "System.Boolean")),
                _ => false
            };
        }

        private static bool TrySemaphore(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var semaphore = (target is GuestObject guest ? guest.FrameworkBase : target) as GuestSemaphore;
            if (semaphore != null && method.Name == "Dispose" && method.HasThis && args.Length == 0 &&
                CancellationSignature(method) && CapabilityType(method.DeclaringType, "System.IDisposable") &&
                CapabilityType(method.ReturnType, "System.Void"))
            {
                semaphore.Dispose(vm);
                return true;
            }
            if (!IsSemaphoreApi(method))
            {
                return false;
            }

            if (method.Name == ".ctor" && (construct || target is GuestObject))
            {
                int initialCount = (int)args[0]!;
                int maxCount = args.Length == 1 ? int.MaxValue : (int)args[1]!;
                ArgumentOutOfRangeException.ThrowIfNegative(initialCount);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(initialCount, maxCount);
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
                var owner = target as GuestObject;
                var created = new GuestSemaphore(method.DeclaringType, initialCount, maxCount, owner);
                if (owner == null)
                {
                    result = created;
                }
                else
                {
                    owner.FrameworkBase = created;
                }
                return true;
            }
            if (semaphore == null)
            {
                return false;
            }

            switch (method.Name)
            {
                case "get_CurrentCount": result = semaphore.Count; return true;
                case "WaitAsync": result = semaphore.Wait(vm, method.ReturnType, args.Length == 0 ? CancellationToken.None : args[0]!); return true;
                case "Release": result = semaphore.Release(vm, args.Length == 0 ? 1 : (int)args[0]!); return true;
                case "Dispose" when args.Length == 0: semaphore.Dispose(vm); return true;
                case "Dispose":
                    if (args is [true])
                    {
                        semaphore.Close(vm);
                    }
                    return true;
                default: return false;
            }
        }
    }
}
