using System.Threading.Channels;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record GuestChannelReader(TypeReference Type, GuestChannel Owner) : IFrameworkValue
        {
            internal TypeReference Element => Owner.Element;
            internal bool TryRead(ManagedVm vm, out object? item) => Owner.TryRead(vm, out item);
            internal GuestAwaitable WaitToRead(ManagedVm vm, TypeReference valueTaskType, object? token) =>
                Owner.WaitToRead(vm, valueTaskType, token, sourceBacked: false);
        }

        private sealed record GuestChannelWriter(TypeReference Type, GuestChannel Owner) : IFrameworkValue;

        private sealed class GuestChannel : IFrameworkValue
        {
            private const int MaxPendingOperations = 4096;
            private readonly int? capacity;
            private readonly BoundedChannelFullMode fullMode;
            private readonly bool singleReader;
            private readonly bool synchronous;
            private readonly BclDelegate? dropped;
            private readonly LinkedList<object?> items = new();
            private LinkedList<ChannelOperation> reads = new(), writes = new(), readWaits = new(), writeWaits = new();
            private int pending;
            private bool closed;
            private object? failure;

            public TypeReference Type { get; }
            internal TypeReference Element { get; }
            internal GuestChannelReader Reader { get; }
            internal GuestChannelWriter Writer { get; }
            internal GuestTask Completion { get; }
            private bool Rendezvous => capacity == 0;
            internal bool CanCount => !singleReader;
            internal int Count => CanCount ? items.Count : throw new NotSupportedException();

            internal GuestChannel(GenericInstanceType type, int? capacity, BoundedChannelFullMode fullMode, bool singleReader,
                bool synchronous, BclDelegate? dropped)
            {
                Type = type;
                Element = type.GenericArguments[0];
                this.capacity = capacity;
                this.fullMode = fullMode;
                this.singleReader = capacity == null && singleReader;
                this.synchronous = synchronous;
                this.dropped = dropped;
                Reader = new(SideType("ChannelReader`1"), this);
                Writer = new(SideType("ChannelWriter`1"), this);
                Completion = new GuestTask(new TypeReference("System.Threading.Tasks", "Task", type.Module, type.Module.TypeSystem.CoreLibrary),
                    options: TaskOptions(synchronous), inlineAwaiters: synchronous);

                GenericInstanceType SideType(string name)
                {
                    var side = new GenericInstanceType(new TypeReference(ChannelsNamespace, name, type.Module, type.ElementType.Scope));
                    side.GenericArguments.Add(Element);
                    return side;
                }
            }

            internal bool TryPeek(ManagedVm vm, out object? item)
            {
                if (items.First is { } first)
                {
                    item = CopyElement(vm, Element, first.Value);
                    return true;
                }
                if (!closed && Rendezvous && writes.First is { } writer)
                {
                    item = CopyElement(vm, Element, writer.Value.Item);
                    return true;
                }
                item = null;
                return false;
            }

            internal bool TryRead(ManagedVm vm, out object? item)
            {
                if (items.First is { } first)
                {
                    item = CopyElement(vm, Element, first.Value);
                    items.RemoveFirst();
                    if (closed)
                    {
                        if (items.Count == 0)
                        {
                            FinishCompletion(vm);
                        }
                    }
                    else if (Take(writes) is { } writer)
                    {
                        items.AddLast(writer.Item);
                        writer.Task.Finish(vm, null, null);
                    }
                    else
                    {
                        Signal(vm, ref writeWaits);
                    }
                    return true;
                }
                if (!closed && Rendezvous && Take(writes) is { } pendingWriter)
                {
                    item = CopyElement(vm, Element, pendingWriter.Item);
                    pendingWriter.Task.Finish(vm, null, null);
                    return true;
                }
                item = null;
                return false;
            }

            internal bool TryWrite(ManagedVm vm, object? item)
            {
                // A zero-capacity drop channel's synchronous TryWrite accepts a discarded item
                // even after completion. Its asynchronous writer still reports closure.
                if (closed)
                {
                    if (!Rendezvous || fullMode == BoundedChannelFullMode.Wait)
                    {
                        return false;
                    }
                    Drop(vm, item);
                    return true;
                }
                if (reads.First != null)
                {
                    var value = CopyElement(vm, Element, item);
                    Take(reads)!.Task.Finish(vm, value, null);
                    return true;
                }
                if (!Rendezvous && items.Count < (capacity ?? int.MaxValue))
                {
                    CheckLength(items.Count + 1);
                    items.AddLast(CopyElement(vm, Element, item));
                    Signal(vm, ref readWaits);
                    return true;
                }
                if (fullMode == BoundedChannelFullMode.Wait)
                {
                    return false;
                }
                if (Rendezvous || fullMode == BoundedChannelFullMode.DropWrite)
                {
                    Drop(vm, item);
                }
                else
                {
                    var value = CopyElement(vm, Element, item);
                    var removed = fullMode == BoundedChannelFullMode.DropNewest ? items.Last! : items.First!;
                    items.Remove(removed);
                    items.AddLast(value);
                    Drop(vm, removed.Value);
                }
                return true;
            }

            private void Drop(ManagedVm vm, object? item)
            {
                if (dropped != null)
                {
                    InvokeDelegate(vm, dropped, [CopyElement(vm, Element, item)]);
                }
            }

            internal GuestAwaitable ReadAsync(ManagedVm vm, TypeReference type, object? token)
            {
                token ??= CancellationToken.None;
                if (CancellationRequested(token))
                {
                    return Finished(vm, type, canceledToken: token);
                }
                if (TryRead(vm, out var item))
                {
                    return new(type, null, item);
                }
                if (closed)
                {
                    return CancellationError(failure) is { } canceled
                        ? Finished(vm, type, canceledToken: RequestedOrCanceledToken(canceled))
                        : Finished(vm, type, error: ClosedError());
                }

                var read = AddOperation(vm, reads, type, token, synchronous, replace: singleReader);
                if (Rendezvous)
                {
                    Signal(vm, ref writeWaits);
                }
                return read;
            }

            internal GuestAwaitable WriteAsync(ManagedVm vm, TypeReference type, object? item, object? token)
            {
                token ??= CancellationToken.None;
                if (CancellationRequested(token))
                {
                    return Finished(vm, type, canceledToken: token);
                }
                if (closed)
                {
                    return Finished(vm, type, error: ClosedError());
                }
                if (TryWrite(vm, item))
                {
                    return new(type, null, null);
                }

                var write = AddOperation(vm, writes, type, token, InlineRendezvousWriter(writes, token), CopyElement(vm, Element, item));
                if (Rendezvous)
                {
                    Signal(vm, ref readWaits);
                }
                return write;
            }

            internal GuestAwaitable WaitToRead(ManagedVm vm, TypeReference type, object? token, bool sourceBacked = true)
            {
                token ??= CancellationToken.None;
                if (CancellationRequested(token))
                {
                    return Finished(vm, type, canceledToken: token);
                }
                if (items.Count > 0 || !closed && Rendezvous && writes.Count > 0)
                {
                    return new(type, null, true);
                }
                return closed ? Finished(vm, type, false, failure) :
                    AddOperation(vm, readWaits, type, token, synchronous, replace: singleReader, sourceBacked: sourceBacked);
            }

            internal GuestAwaitable WaitToWrite(ManagedVm vm, TypeReference type, object? token)
            {
                token ??= CancellationToken.None;
                if (CancellationRequested(token))
                {
                    return Finished(vm, type, canceledToken: token);
                }
                if (closed)
                {
                    return Finished(vm, type, false, failure);
                }
                if (fullMode != BoundedChannelFullMode.Wait || items.Count < (capacity ?? int.MaxValue) || Rendezvous && reads.Count > 0)
                {
                    return new(type, null, true);
                }
                return AddOperation(vm, writeWaits, type, token, InlineRendezvousWriter(writeWaits, token));
            }

            internal bool TryComplete(ManagedVm vm, object? error)
            {
                if (closed)
                {
                    return false;
                }

                closed = true;
                failure = error;
                // The completion task may run guest code immediately. Own the old queues
                // before completing it and finish it before waking readers of an empty channel.
                var pendingReads = Detach(ref reads);
                var pendingWrites = Detach(ref writes);
                var pendingReadWaits = Detach(ref readWaits);
                var pendingWriteWaits = Detach(ref writeWaits);
                if (items.Count == 0)
                {
                    FinishCompletion(vm);
                }
                if (pendingReads is { Count: > 0 }) Settle(vm, pendingReads, null, ClosedError());
                if (pendingWrites is { Count: > 0 }) Settle(vm, pendingWrites, null, ClosedError());
                Settle(vm, pendingReadWaits, false, failure);
                Settle(vm, pendingWriteWaits, false, failure);
                return true;
            }

            private void FinishCompletion(ManagedVm vm)
            {
                if (CancellationError(failure) is { } canceled)
                {
                    Completion.FinishCanceled(vm, CancellationErrorToken(canceled));
                }
                else
                {
                    Completion.Finish(vm, null, failure);
                }
            }

            private object ClosedError() => CancellationError(failure) != null ? failure! : new ChannelClosedException(AsException(failure));

            private static object RequestedOrCanceledToken(OperationCanceledException canceled)
            {
                var token = CancellationErrorToken(canceled);
                return CancellationRequested(token) ? token : new CancellationToken(true);
            }

            private static TaskCreationOptions TaskOptions(bool inline) => inline ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously;

            private bool InlineRendezvousWriter(LinkedList<ChannelOperation> queue, object token) =>
                Rendezvous && synchronous && (CancellationCanBeCanceled(token) || queue.Count != 0);

            private static GuestAwaitable Finished(ManagedVm vm, TypeReference type, object? value = null, object? error = null, object? canceledToken = null)
            {
                if (error == null && canceledToken == null)
                {
                    return new(type, null, value);
                }
                var task = new GuestTask(TaskType(type));
                if (canceledToken != null)
                {
                    task.FinishCanceled(vm, canceledToken);
                }
                else
                {
                    task.Finish(vm, null, error);
                }
                return new(type, task, null);
            }

            private GuestAwaitable AddOperation(ManagedVm vm, LinkedList<ChannelOperation> queue, TypeReference type, object token,
                bool inline, object? item = null, bool replace = false, bool sourceBacked = true)
            {
                if (pending == MaxPendingOperations && (!replace || queue.Count == 0))
                {
                    throw new VmLimitException("Too many pending operations on one mod channel.");
                }

                var task = new GuestTask(TaskType(type), inlineAwaiters: inline);
                var operation = new ChannelOperation(task, item);
                var node = new LinkedListNode<ChannelOperation>(operation);
                if (token is GuestCancellationToken cancelable)
                {
                    operation.Registration = cancelable.Source.AddCallback(new GuestCancellationCallback(active =>
                    {
                        if (node.List is { } owner)
                        {
                            owner.Remove(node);
                            pending--;
                            Cancel(active, task, token);
                        }
                    }));
                }

                var replaced = replace ? Take(queue) : null;
                queue.AddLast(node);
                pending++;
                if (replaced != null)
                {
                    Cancel(vm, replaced.Task, CancellationToken.None);
                }
                return sourceBacked ? new GuestAwaitable(type, null, null, new ChannelValueTaskSource(task)) : new GuestAwaitable(type, task, null);
            }

            private static void Cancel(ManagedVm vm, GuestTask task, object token)
            {
                var module = task.Type.Module;
                var type = new TypeReference("System", "OperationCanceledException", module, module.TypeSystem.CoreLibrary);
                var error = NewCancellationError(type, new OperationCanceledException().Message, null, token);
                task.Finish(vm, null, error, canceled: true);
            }

            private ChannelOperation? Take(LinkedList<ChannelOperation> queue)
            {
                if (queue.First is not { } node)
                {
                    return null;
                }
                queue.RemoveFirst();
                pending--;
                node.Value.Registration.Unregister();
                return node.Value;
            }

            private static LinkedList<ChannelOperation>? Detach(ref LinkedList<ChannelOperation> queue)
            {
                if (queue.Count == 0)
                {
                    return null;
                }
                var detached = queue;
                queue = new();
                return detached;
            }

            private void Signal(ManagedVm vm, ref LinkedList<ChannelOperation> queue)
            {
                if (Detach(ref queue) is not { } detached)
                {
                    return;
                }
                // Reserve every notified wait before an inline continuation can cancel one.
                vm.ChargeBlock(detached.Count);
                var ready = new GuestTask[detached.Count];
                for (int i = 0; i < ready.Length; i++)
                {
                    ready[i] = Take(detached)!.Task;
                }
                foreach (var task in ready)
                {
                    task.Finish(vm, true, null);
                }
            }

            private void Settle(ManagedVm vm, LinkedList<ChannelOperation>? queue, object? value, object? error)
            {
                if (queue == null)
                {
                    return;
                }
                vm.ChargeBlock(queue.Count);
                bool canceled = CancellationError(error) != null;
                while (Take(queue) is { } operation)
                {
                    operation.Task.Finish(vm, value, error, canceled);
                }
            }

            private sealed class ChannelOperation(GuestTask task, object? item)
            {
                internal GuestTask Task { get; } = task;
                internal object? Item { get; } = item;
                internal GuestCancellationRegistration Registration;
            }
        }
    }
}
