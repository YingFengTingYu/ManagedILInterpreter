using System.Collections.Concurrent;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private FinalizerInbox? finalizerInbox;
        private readonly AssemblyTypeCache<string, MethodReference?> finalizerSlots = new();
        private bool drainingFinalizers;

        internal sealed class FinalizerInbox
        {
            private ConcurrentQueue<FinalizableObject>? queue = new();
            internal ConcurrentQueue<FinalizableObject>? Queue => Volatile.Read(ref queue);
            internal void Close() => Interlocked.Exchange(ref queue, null);
        }

        internal sealed class FinalizableObject(TypeReference type, MethodReference slot, FinalizerInbox inbox)
            : GuestObject(type, false)
        {
            internal MethodReference Slot => slot;
            private const int Complete = 0, Registered = 1, Pending = 2;
            private int state = Registered;

            // Only the owning VM executes IL. The host finalizer thread signals it and returns.
            ~FinalizableObject()
            {
                if (Interlocked.CompareExchange(ref state, Pending, Registered) == Registered)
                {
                    inbox.Queue?.Enqueue(this);
                }
            }

            internal bool TakePending() => Interlocked.CompareExchange(ref state, Complete, Pending) == Pending;

            internal void SetRegistration(bool register)
            {
                if (register)
                {
                    if (Interlocked.CompareExchange(ref state, Registered, Complete) == Complete)
                    {
                        GC.ReRegisterForFinalize(this);
                    }
                }
                else
                {
                    Interlocked.Exchange(ref state, Complete);
                    GC.SuppressFinalize(this);
                }
            }
        }

        internal GuestObject AllocateObject(TypeReference type, bool isStruct)
        {
            if (isStruct)
            {
                return NewStructStorage(type);
            }

            string key = TypeKey(type);
            var slots = finalizerSlots.For(type);
            if (!slots.TryGetValue(key, out var slot))
            {
                var system = type.Module.TypeSystem;
                var declaration = new MethodReference("Finalize", system.Void, system.Object) { HasThis = true };
                slot = ResolveVirtualMethod(declaration, system.Object, type, null) == null ? null : declaration;
                slots.Add(key, slot);
            }
            return slot == null ? new GuestObject(type, false) : new FinalizableObject(type, slot, finalizerInbox ??= new());
        }

        internal void RunPendingFinalizers()
        {
            if (drainingFinalizers || finalizerInbox?.Queue is not { IsEmpty: false } queue)
            {
                return;
            }

            drainingFinalizers = true;
            try
            {
                while (queue.TryDequeue(out var obj))
                {
                    if (!obj.TakePending())
                    {
                        continue;
                    }

                    try { Call(obj.Slot, GenericContext.Empty, obj, [], virtualCall: true); }
                    catch (Exception ex) when (ex is not (VmFaultException or VmLimitException or OutOfMemoryException))
                    {
                        Profile.StandardError?.WriteLine($"Mod finalizer for '{obj.Type.FullName}' failed: {ex.Message}");
                    }
                }
            }
            finally { drainingFinalizers = false; }
        }
    }
}
