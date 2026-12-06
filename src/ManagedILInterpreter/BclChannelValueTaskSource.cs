using System.Threading.Tasks.Sources;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Channel operations consume their source token in GetResult. An iterator
        // instead owns the version and invalidates it when starting its next call.
        private sealed class ChannelValueTaskSource(GuestTask task, Func<bool>? isValid = null) : ValueTaskSourceHandle
        {
            private bool consumed;
            private bool registered;

            internal override ValueTaskSourceStatus Status(ManagedVm vm)
            {
                CheckToken();
                if (!task.Completed)
                {
                    return ValueTaskSourceStatus.Pending;
                }
                if (task.Canceled)
                {
                    return ValueTaskSourceStatus.Canceled;
                }
                return task.Succeeded ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Faulted;
            }

            internal override object? Result(ManagedVm vm)
            {
                CheckToken();
                if (!task.Completed)
                {
                    throw OperationError("The asynchronous operation has not completed.");
                }
                Consume();
                return task.ReadCompleted(vm, aggregate: false);
            }

            internal override void Register(ManagedVm vm, Action callback, object? state, int flags)
            {
                CheckToken();
                ReserveContinuation();
                task.OnCompleted(vm, callback);
            }

            public override GuestTask AsTask(ManagedVm vm, TypeReference type)
            {
                CheckToken();
                if (task.Completed)
                {
                    Consume();
                    if (task.Succeeded)
                    {
                        return SuccessfulGuestTask(vm, type, task.Result);
                    }
                    var failed = new GuestTask(type);
                    failed.CopyCompletionFrom(vm, task);
                    return failed;
                }

                ReserveContinuation();
                var bridge = new GuestTask(type, inlineAwaiters: true);
                task.OnCompleted(vm, () =>
                {
                    if (!ValidToken)
                    {
                        bridge.Finish(vm, null, InvalidToken());
                        return;
                    }
                    Consume();
                    bridge.CopyCompletionFrom(vm, task);
                });
                return bridge;
            }

            private bool ValidToken => !consumed && isValid?.Invoke() != false;

            private void CheckToken()
            {
                if (!ValidToken)
                {
                    throw InvalidToken();
                }
            }

            private InvalidOperationException OperationError(string message) => isValid == null ? new(message) : new();

            private InvalidOperationException InvalidToken() =>
                OperationError("The result of the operation was already consumed and may not be used again.");

            private void ReserveContinuation()
            {
                if (registered)
                {
                    throw OperationError("Another continuation was already registered.");
                }
                registered = true;
            }

            private void Consume() => consumed = isValid == null;
        }
    }
}
