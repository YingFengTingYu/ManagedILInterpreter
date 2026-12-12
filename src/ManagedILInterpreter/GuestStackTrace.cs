using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal sealed record GuestStackFrame(MethodDefinition? Method, int Offset, string? File = null, int Line = 0, int Column = 0, bool EndsDispatch = false)
    {
        public override string ToString() => Method == null ? "<unknown method>" : $"{Method.DeclaringType.FullName}.{Method.Name} (IL_{Offset:X4})" +
            (File == null ? string.Empty : $" in {File}:line {Line}");
    }

    internal sealed record GuestStackTrace(GuestStackFrame[] Frames, string? Remote = null)
    {
        internal const string DispatchSeparator = "--- End of stack trace from previous location ---";
        public override string ToString() => Remote + string.Join(Environment.NewLine, Frames.Select(f =>
            "   at " + f + (f.EndsDispatch ? Environment.NewLine + DispatchSeparator : string.Empty)));
    }

    // Transport a saved guest trace as far as the interpreter's first-pass exception search.
    internal sealed class RestoredGuestException(Exception cause, GuestStackTrace? snapshot) : Exception(null, cause)
    {
        internal Exception Cause => InnerException!;
        internal GuestStackTrace? Snapshot => snapshot;
    }

    internal partial class ManagedVm
    {
        private readonly PortableResettableWeakTable<object, GuestStackTrace> exceptionTraces = new();

        internal GuestStackTrace? ExceptionTrace(object error) => exceptionTraces.TryGetValue(error, out var trace) ? trace : null;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
        private static readonly Lazy<System.Reflection.FieldInfo> ExceptionSourceField =
            new(() => PortableHostReflection.Field(typeof(Exception), "_source"));
        private static string? StoredSource(Exception error) => (string?)ExceptionSourceField.Value.GetValue(error);
#else
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_source")]
        private static extern ref string? StoredSource(Exception error);
#endif

        internal string? ExceptionSource(Exception error)
        {
            // Source is lazy. Preserve an explicitly assigned value, including one whose
            // text happens to match the interpreter assembly.
            bool useTrace = StoredSource(error) == null;
            var source = error.Source;
            if (useTrace && (source == null || source == typeof(ManagedVm).Assembly.GetName().Name) &&
                ExceptionTrace(error)?.Frames.FirstOrDefault()?.Method is { } origin)
            {
                error.Source = source = origin.Module.Assembly.Name.Name;
            }
            return source;
        }

        internal void RememberTrace(object error, GuestStackTrace? previous, GuestStackFrame[] frames, bool rethrow, bool dispatch)
        {
            if (previous is { Frames.Length: > 0 } && (rethrow || dispatch))
            {
                int skip = rethrow && frames.Length > 0 ? 1 : 0;
                ChargeBlock(checked((previous.Frames.Length + frames.Length - skip) * IntPtr.Size));
                frames = [.. previous.Frames, .. frames.AsSpan(skip)];
                if (dispatch)
                {
                    int last = previous.Frames.Length - 1;
                    frames[last] = frames[last] with { EndsDispatch = true };
                }
            }

            exceptionTraces.AddOrUpdate(error, new(frames, previous?.Remote));
        }

        internal string TraceText(GuestStackTrace trace) =>
            new GuestStackTrace(trace.Frames.Select(f => Assemblies.SourceFrame(f, ReadSymbolPoint)).ToArray(), trace.Remote).ToString();

        internal bool ReadSymbolPoint()
        {
            Tick();
            return true;
        }

        internal void PublishExceptionTrace(Exception error)
        {
            // Game diagnostics must also work when the mod has used up its last instruction.
            int remainingPoints = 8192;
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
            {
                if (ExceptionTrace(cause is GuestException guest ? guest.Value : cause) is not { } trace)
                {
                    continue;
                }
                // Keep host diagnostics readable after this VM and its PDB readers have been released.
                var frames = trace.Frames.Take(limits.MaximumCallDepth)
                    .Select(f => Assemblies.SourceFrame(f, () => remainingPoints-- > 0)).ToArray();
                var text = new GuestStackTrace(frames, trace.Remote).ToString();
                IlSession.RecordGuestStackTrace(cause, trace.Frames.Length == frames.Length ? text : text + Environment.NewLine + "   ...");
            }
        }

        internal void SetRemoteTrace(object error, string text)
        {
            if (ExceptionTrace(error) != null)
            {
                throw new InvalidOperationException("The exception already has a stack trace.");
            }

            exceptionTraces.Add(error, new([], text + Environment.NewLine + GuestStackTrace.DispatchSeparator + Environment.NewLine));
        }
    }

    public sealed partial class IlSession
    {
        private static readonly PortableResettableWeakTable<Exception, string> guestTraces = new();

        internal static void RecordGuestStackTrace(Exception error, string trace) => guestTraces.AddOrUpdate(error, trace);

        /// <summary>Returns the guest stack trace for an exception, including source locations when a matching portable PDB was provided.</summary>
        public static string? GetGuestStackTrace(Exception error)
        {
            PortableHostGuards.ThrowIfNull(error);
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
            {
                if (guestTraces.TryGetValue(cause, out var trace))
                {
                    return trace;
                }
            }
            return null;
        }
    }

    internal static partial class IlMachine
    {
        internal static GuestStackFrame[] CaptureFrames(ManagedVm vm) => Frame.Capture(vm, active, null);

        internal static AssemblyDefinition CurrentAssembly(ManagedVm vm, bool caller) => CurrentModule(vm, caller).Assembly;

        internal static ModuleDefinition CurrentModule(ManagedVm vm, bool caller) => Frame.ModuleAt(vm, caller);

        private sealed partial class Frame
        {
            internal static ModuleDefinition ModuleAt(ManagedVm vm, bool caller)
            {
                var frame = active;
                if (frame == null || frame.Vm != vm)
                {
                    throw new VmFaultException("No active guest frame.");
                }

                return (caller && frame.caller?.Vm == vm ? frame.caller : frame).Method.Module;
            }

            internal static GuestStackFrame[] Capture(ManagedVm vm, Frame? frame, Frame? stop)
            {
                var frames = new List<GuestStackFrame>();
                for (; frame != null && frame.Vm == vm; frame = frame.caller)
                {
                    if (!frame.filter)
                    {
                        frames.Add(new(frame.Method, frame.current?.Offset ?? -1));
                    }

                    if (frame == stop)
                    {
                        break;
                    }
                }
                return frames.ToArray();
            }

        }
    }

    internal static partial class ManagedBcl
    {
        internal static bool IsStackApi(MethodReference method) => (method.DeclaringType.FullName, method.Name) switch
        {
            ("System.Diagnostics.StackTrace", ".ctor" or "get_FrameCount" or "GetFrame" or "GetFrames" or "ToString") => true,
            ("System.Diagnostics.StackFrame", ".ctor" or "GetMethod" or "GetFileName" or "GetFileColumnNumber" or
                "GetFileLineNumber" or "GetNativeOffset" or "GetILOffset" or "ToString") => true,
            _ => false
        };

        private static bool TryStackApi(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method.DeclaringType.FullName == "System.Reflection.MethodBase" && method.Name == "GetCurrentMethod" &&
                !method.HasThis && args.Length == 0)
            {
                var current = IlMachine.CaptureFrames(vm)[0].Method!;
                result = new BclMethod(current, current.DeclaringType, current.DeclaringType);
                return true;
            }
            if (method.DeclaringType.FullName == "System.Exception" && method.Name == "get_StackTrace" && target != null)
            {
                result = vm.ExceptionTrace(target) is { } capturedTrace ? vm.TraceText(capturedTrace) : null;
                return true;
            }
            if (!IsStackApi(method))
            {
                return false;
            }

            if (method.Name == ".ctor")
            {
                bool frame = method.DeclaringType.Name == "StackFrame";
                if (frame && args is [string file, int line, ..])
                {
                    result = new GuestStackFrame(null, -1, file, line, args.Length == 3 ? (int)args[2]! : 0);
                    return true;
                }
                if (!frame && args is [GuestStackFrame single]) { result = new GuestStackTrace([single]); return true; }
                int skip = 0;
                bool needFiles = false;
                GuestStackFrame[]? captured = null;
                for (int i = 0; i < args.Length; i++)
                {
                    switch (method.Parameters[i].ParameterType.FullName)
                    {
                        case "System.Boolean": needFiles = (bool)args[i]!; break;
                        case "System.Int32": skip = (int)args[i]!; break;
                        case "System.Exception":
                            PortableHostGuards.ThrowIfNull(args[i]);
                            captured = vm.ExceptionTrace(args[i]!)?.Frames ?? [];
                            break;
                        default: return false;
                    }
                }
                if (skip < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(skip));
                }

                captured ??= IlMachine.CaptureFrames(vm);
                GuestStackFrame Source(GuestStackFrame item) => needFiles ? vm.Assemblies.SourceFrame(item, vm.ReadSymbolPoint) : item;
                result = frame ? Source(captured.ElementAtOrDefault(skip) ?? new GuestStackFrame(null, -1)) :
                    new GuestStackTrace(captured.Skip(skip).Select(Source).ToArray());
                return true;
            }
            if (target is GuestStackFrame item)
            {
                switch (method.Name)
                {
                    case "GetMethod":
                        result = item.Method is { } m ? new BclMethod(m, m.DeclaringType, m.DeclaringType) : null; return true;
                    case "GetFileName": result = item.File; return true;
                    case "GetFileLineNumber": result = item.Line; return true;
                    case "GetFileColumnNumber": result = item.Column; return true;
                    case "GetILOffset": result = item.Offset; return true;
                    case "GetNativeOffset": result = -1; return true;
                    case "ToString": result = item.ToString(); return true;
                }
            }
            if (target is GuestStackTrace trace)
            {
                switch (method.Name)
                {
                    case "get_FrameCount": result = trace.Frames.Length; return true;
                    case "GetFrame" when args is [int index]: result = trace.Frames.ElementAtOrDefault(index); return true;
                    case "GetFrames":
                        var array = vm.NewArray(((ArrayType)method.ReturnType).ElementType, GenericContext.Empty, trace.Frames.Length);
                        trace.Frames.CopyTo(array, 0); result = array; return true;
                    case "ToString": result = trace.ToString(); return true;
                }
            }
            return false;
        }
    }
}
