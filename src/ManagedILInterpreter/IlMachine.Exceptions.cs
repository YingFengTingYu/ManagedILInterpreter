using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private sealed record ExceptionWrapping(bool Enabled);
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AssemblyDefinition, ExceptionWrapping> exceptionWrapping = new();
        private bool hasWrappedNonException;

        internal Exception ExceptionToThrow(object value, ModuleDefinition module)
        {
            // An explicitly thrown exception object is a guest throw, even if the host
            // treats a fault of this type from native execution as non-recoverable.
            if (value is AccessViolationException) return new GuestException(value);
            if (value is Exception exception) return exception;
            if (value is GuestObject guest && IsGuestAssignable(guest.Type,
                new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary)))
            {
                var cause = new GuestException(guest);
                return Bindings?.PrepareThrow(guest, cause) ?? cause;
            }
            hasWrappedNonException = true;
            return new RuntimeWrappedException(value);
        }

        internal object? ExceptionForHandler(object value, AssemblyDefinition assembly, bool matching = false)
        {
            // CoreCLR matches typed catches against the payload in legacy assemblies. Filter and
            // catch entry unwrap an explicitly constructed wrapper after the first automatic wrap.
            if (value is not RuntimeWrappedException wrapped || (!matching && !hasWrappedNonException)) return value;
            bool wraps = exceptionWrapping.GetValue(assembly, static image => new(ManagedBcl.WrapsNonExceptionThrows(image))).Enabled;
            return wraps ? wrapped : wrapped.WrappedException;
        }
    }

    internal static partial class IlMachine
    {
        internal static bool Catchable(Exception error) => error is not
            (VmLimitException or VmFaultException or StackOverflowException or OutOfMemoryException or AccessViolationException);

        // Filters outside reflection and type initialization see the wrapper only after the callee unwinds.
        [ThreadStatic] private static Frame? exceptionBoundary;
        internal readonly ref struct ExceptionBoundary
        {
            private readonly Frame? previous;
            public ExceptionBoundary()
            {
                previous = exceptionBoundary;
                exceptionBoundary = active;
            }
            public void Dispose() => exceptionBoundary = previous;
        }

        private sealed partial class Frame
        {
            private sealed class Propagation(Exception cause, object thrown, Frame? target, ExceptionHandler? handler)
                : Exception(null, cause)
            {
                internal readonly Exception Cause = cause;
                internal readonly object Thrown = thrown;
                internal readonly Frame? Target = target;
                internal readonly ExceptionHandler? Handler = handler;
            }

            private sealed class Unwind(Instruction? destination, Propagation? exception, ExceptionHandler[] cleanups)
            {
                internal readonly Instruction? Destination = destination;
                internal readonly Propagation? Exception = exception;
                internal readonly ExceptionHandler[] Cleanups = cleanups;
                internal int Next;
                internal ExceptionHandler? Running;
            }

            private Stack<Unwind>? pending;
            private Dictionary<ExceptionHandler, Exception>? caught;
            private Propagation? escaping;

            private IEnumerable<ExceptionHandler> Protecting(Instruction at) => Method.Body.ExceptionHandlers
                .Where(h => Contains(h.TryStart, h.TryEnd, at))
                .OrderByDescending(h => h.TryStart.Offset)
                .ThenBy(h => h.TryEnd?.Offset ?? int.MaxValue);

            private static bool Contains(Instruction start, Instruction? end, Instruction? at) =>
                at is not null && at.Offset >= start.Offset && (end is null || at.Offset < end.Offset);

            private Propagation Search(Exception ex)
            {
                var restored = ex as RestoredGuestException;
                ex = restored?.Cause ?? ex;
                object value = ex is GuestException guest ? guest.Value : ex;
                if (value is Exception hostFault && Vm.Bindings != null)
                {
                    value = Vm.Bindings.ImportFault(hostFault);
                    ex = new GuestException(value, hostFault.InnerException);
                }
                var previous = restored == null ? Vm.ExceptionTrace(value) : restored.Snapshot;
                bool rethrow = current.OpCode.Code == Code.Rethrow;
                void Record(Frame stop) => Vm.RememberTrace(value, previous, Capture(Vm, this, stop), rethrow, restored != null);
                Frame last = this;
                for (Frame? frame = this; frame is not null && frame != exceptionBoundary && frame.Vm == Vm; frame = frame.caller)
                {
                    last = frame;
                    foreach (var handler in frame.Protecting(frame.current))
                    {
                        if (handler.HandlerType == ExceptionHandlerType.Catch &&
                            (handler.CatchType is null || Vm.IsInstance(Vm.ExceptionForHandler(value, frame.Method.Module.Assembly, matching: true),
                                handler.CatchType, frame.generics)))
                        {
                            Record(frame);
                            return new Propagation(ex, value, frame, handler);
                        }

                        if (handler.HandlerType == ExceptionHandlerType.Filter)
                        {
                            Record(frame);
                            if (frame.EvaluateFilter(handler, Vm.ExceptionForHandler(value, frame.Method.Module.Assembly)))
                            {
                                Record(frame);
                                return new Propagation(ex, value, frame, handler);
                            }
                        }
                    }
                    if (frame.filter)
                    {
                        break;
                    }
                }
                Record(last);
                return new Propagation(ex, value, null, null);
            }

            private bool EvaluateFilter(ExceptionHandler clause, object? value)
            {
                var evaluation = new Frame(this, clause.FilterStart, value);
                try { return evaluation.Run() is true; }
                // A normal exception escaping a filter is defined by the CLI as a false result.
                catch (Exception ex) when (Catchable(ex)) { return false; }
            }

            private void BeginException(Propagation propagation)
            {
                var destination = propagation.Target == this ? propagation.Handler!.HandlerStart : null;
                // An exception caught inside an already running finally resumes that finally
                // after the catch. One caught outside replaces the pending transfer instead.
                while (pending is { Count: > 0 } && pending.Peek().Running is { } running &&
                       !Contains(running.HandlerStart, running.HandlerEnd, destination))
                {
                    pending.Pop();
                }

                BeginUnwind(destination, propagation);
            }

            private void Leave(Instruction destination) => BeginUnwind(destination, null);

            private void BeginUnwind(Instruction? destination, Propagation? error)
            {
                stack.Clear();
                var cleanups = Protecting(current).Where(h =>
                    (h.HandlerType == ExceptionHandlerType.Finally || error is not null && h.HandlerType == ExceptionHandlerType.Fault)
                    && !Contains(h.TryStart, h.TryEnd, destination)).ToArray();
                var unwind = new Unwind(destination, error, cleanups);
                (pending ??= new()).Push(unwind);
                ContinueUnwind(unwind);
            }

            private void EndFinally()
            {
                if (pending is not { Count: > 0 } || pending.Peek().Running is not { } running ||
                    !Contains(running.HandlerStart, running.HandlerEnd, current))
                {
                    throw Invalid("endfinally outside the current exception handler");
                }

                stack.Clear();
                ContinueUnwind(pending.Peek());
            }

            private void ContinueUnwind(Unwind unwind)
            {
                if (unwind.Next < unwind.Cleanups.Length)
                {
                    unwind.Running = unwind.Cleanups[unwind.Next++];
                    next = unwind.Running.HandlerStart;
                    return;
                }
                pending!.Pop();
                if (unwind.Exception is { } error)
                {
                    if (error.Target != this)
                    {
                        escaping = error;
                        return;
                    }
                    (caught ??= new())[error.Handler!] = error.Cause;
                    stack.Push(Vm.ExceptionForHandler(error.Thrown, Method.Module.Assembly));
                }
                next = unwind.Destination;
            }

            private void Escape(Propagation error)
            {
                if (!filter && caller != exceptionBoundary && caller?.Vm == Vm)
                {
                    throw error;
                }

                ExceptionDispatchInfo.Capture(error.Cause).Throw();
            }

            private void Rethrow()
            {
                var handler = caught?.Keys.Where(h => Contains(h.HandlerStart, h.HandlerEnd, current))
                    .OrderByDescending(h => h.HandlerStart.Offset).ThenBy(h => h.HandlerEnd?.Offset ?? int.MaxValue)
                    .FirstOrDefault();
                if (handler is null)
                {
                    throw Invalid("rethrow outside a catch handler");
                }

                ExceptionDispatchInfo.Capture(caught![handler]).Throw();
            }
        }
    }
}
