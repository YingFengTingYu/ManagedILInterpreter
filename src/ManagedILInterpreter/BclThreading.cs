using System.Diagnostics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed class GuestThreadInfo(int id, object? entry)
    {
        internal int Id { get; } = id;
        internal object? Entry { get; } = entry;
    }

    internal partial class ManagedVm
    {
        // Every mod owns one logical execution thread. Recursive acquisition survives nested callbacks.
        private readonly Dictionary<object, int> monitors = new(PortableIdentityComparer.Instance);
        internal GuestThreadInfo GuestThread { get; } = new(Environment.CurrentManagedThreadId, null);
        internal int GuestThreadId => GuestThread.Id;
        private int nextWorkerId;
        internal GuestThreadInfo NewWorker(object entry)
        {
            if (++nextWorkerId == GuestThreadId)
            {
                ++nextWorkerId;
            }

            return new GuestThreadInfo(nextWorkerId, entry);
        }
        internal bool OwnsMonitor(object target) => monitors.ContainsKey(target);
        internal void EnterMonitor(object target) => monitors[target] = checked(monitors.GetValueOrDefault(target) + 1);
        internal void ExitMonitor(object target)
        {
            int count = monitors.GetValueOrDefault(target);
            if (count == 0)
            {
                throw new SynchronizationLockException();
            }

            if (count == 1)
            {
                monitors.Remove(target);
            }
            else
            {
                monitors[target] = count - 1;
            }
        }
    }

    internal static partial class ManagedBcl
    {
        private sealed class GuestLockScope(TypeReference type, GuestLock? gate) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal GuestLock? Gate = gate;
        }

        private sealed class GuestLock(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type => type;
        }

        private sealed class GuestReaderWriterLock(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal int Writers;
        }

        internal static bool IsSingleThreadApi(MethodReference m)
        {
            string owner = m.DeclaringType.FullName;
            if (owner is "System.Threading.Lock" or "System.Threading.Lock/Scope")
            {
                return m.HasThis && !m.ExplicitThis && m.CallingConvention == MethodCallingConvention.Default &&
                    m is not MethodSpecification && !m.HasGenericParameters && PackageAssemblies.IsFramework(PackageAssemblies.Scope(m.DeclaringType)) &&
                    m.FullName is "System.Void System.Threading.Lock::.ctor()" or
                        "System.Threading.Lock/Scope System.Threading.Lock::EnterScope()" or
                        "System.Void System.Threading.Lock/Scope::Dispose()" or
                        "System.Void System.Threading.Lock::Enter()" or "System.Void System.Threading.Lock::Exit()" or
                        "System.Boolean System.Threading.Lock::get_IsHeldByCurrentThread()";
            }
            if (owner == "System.Threading.ReaderWriterLock")
            {
                return m.HasThis && !m.ExplicitThis && m.CallingConvention == MethodCallingConvention.Default &&
                                m is not MethodSpecification && !m.HasGenericParameters && PackageAssemblies.IsFramework(PackageAssemblies.Scope(m.DeclaringType)) &&
                                m.FullName is "System.Void System.Threading.ReaderWriterLock::.ctor()" or
                                    "System.Void System.Threading.ReaderWriterLock::AcquireWriterLock(System.Int32)" or
                                    "System.Void System.Threading.ReaderWriterLock::ReleaseWriterLock()" or
                                    "System.Boolean System.Threading.ReaderWriterLock::get_IsWriterLockHeld()";
            }

            if (owner is "System.Threading.Volatile" or "System.Threading.Thread" &&
                            m.Name is "Read" or "Write" or "VolatileRead" or "VolatileWrite" && !m.HasThis &&
                            m.Parameters.Count > 0 && m.Parameters[0].ParameterType is ByReferenceType address)
            {
                return m.Name is "Read" or "VolatileRead"
                    ? m.Parameters.Count == 1 && Matches(m.ReturnType, address.ElementType)
                    : m.ReturnType.MetadataType == MetadataType.Void && m.Parameters.Count == 2 && Matches(m.Parameters[1].ParameterType, address.ElementType);
            }
            return (owner, m.Name) switch
            {
                ("System.Diagnostics.Debugger", "get_IsAttached" or "IsLogging") => !m.HasThis && m.Parameters.Count == 0,
                ("System.Environment", "get_NewLine" or "get_HasShutdownStarted") => !m.HasThis && m.Parameters.Count == 0,
                ("System.Threading.Thread", "get_CurrentThread" or "GetDomainID" or "Yield" or "MemoryBarrier") => !m.HasThis && m.Parameters.Count == 0,
                ("System.Threading.Thread", "BeginCriticalRegion" or "EndCriticalRegion") =>
                    !m.HasThis && !m.ExplicitThis && !m.HasGenericParameters && m is not MethodSpecification &&
                    m.CallingConvention == MethodCallingConvention.Default && m.Parameters.Count == 0 &&
                    CapabilityType(m.DeclaringType, owner, "System.Threading.Thread") && CapabilityType(m.ReturnType, "System.Void"),
                ("System.Threading.Thread", "Sleep") => !m.HasThis && m.Parameters is [{ ParameterType.MetadataType: MetadataType.Int32 }],
                ("System.Threading.Thread", "get_ManagedThreadId" or "get_Priority" or "get_IsAlive") => m.HasThis && m.Parameters.Count == 0,
                ("System.Threading.Monitor", "Enter" or "TryEnter" or "Exit" or "IsEntered") =>
                    !m.HasThis && m.Parameters.Count > 0 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Object,
                ("System.Diagnostics.Stopwatch", ".ctor" or "StartNew" or "Start" or "Stop" or "Reset" or "Restart" or
                    "get_Elapsed" or "get_ElapsedTicks" or "get_ElapsedMilliseconds" or "get_IsRunning" or "GetTimestamp") => m.Parameters.Count == 0,
                ("System.Diagnostics.Stopwatch", "GetElapsedTime") => !m.HasThis && !m.HasGenericParameters &&
                    m.ReturnType.FullName == "System.TimeSpan" && ScalarPlatformType(m.ReturnType) && m.Parameters.Count is 1 or 2 &&
                    m.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Int64),
                _ => false
            };
        }

        private static bool TrySingleThreadApi(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!IsSingleThreadApi(method))
            {
                return false;
            }

            if (args is [VmReference address] && method.Name is "Read" or "VolatileRead")
            {
                result = address.Value;
                Thread.MemoryBarrier();
                return true;
            }
            if (args is [VmReference destination, var replacement] && method.Name is "Write" or "VolatileWrite")
            {
                Thread.MemoryBarrier();
                destination.Value = replacement;
                return true;
            }
            switch (method.DeclaringType.FullName, method.Name)
            {
                case ("System.Diagnostics.Debugger", _): result = false; return true;
                case ("System.Threading.Lock", ".ctor"): result = new GuestLock(method.DeclaringType); return true;
                case ("System.Threading.Lock", "EnterScope") when target is GuestLock gate:
                    vm.EnterMonitor(gate);
                    result = new GuestLockScope(method.ReturnType, gate);
                    return true;
                case ("System.Threading.Lock/Scope", "Dispose") when target is GuestLockScope scope:
                    if (scope.Gate is { } held)
                    {
                        vm.ExitMonitor(held);
                        scope.Gate = null;
                    }
                    return true;
                case ("System.Threading.Lock", "Enter") when target is GuestLock gate: vm.EnterMonitor(gate); return true;
                case ("System.Threading.Lock", "Exit") when target is GuestLock gate: vm.ExitMonitor(gate); return true;
                case ("System.Threading.Lock", "get_IsHeldByCurrentThread") when target is GuestLock gate:
                    result = vm.OwnsMonitor(gate); return true;
                case ("System.Threading.ReaderWriterLock", ".ctor"): result = new GuestReaderWriterLock(method.DeclaringType); return true;
                case ("System.Threading.ReaderWriterLock", "get_IsWriterLockHeld") when target is GuestReaderWriterLock check:
                    result = check.Writers != 0; return true;
                case ("System.Threading.ReaderWriterLock", "AcquireWriterLock") when target is GuestReaderWriterLock enter:
                    if ((int)args[0]! < -1)
                    {
                        throw new ArgumentOutOfRangeException("millisecondsTimeout");
                    }

                    enter.Writers = checked(enter.Writers + 1); return true;
                case ("System.Threading.ReaderWriterLock", "ReleaseWriterLock") when target is GuestReaderWriterLock leave:
                    if (leave.Writers == 0)
                    {
                        throw new ApplicationException("The current mod thread does not own the writer lock.");
                    }

                    leave.Writers--; return true;
                case ("System.Environment", "get_NewLine"): result = Environment.NewLine; return true;
                case ("System.Environment", "get_HasShutdownStarted"): result = false; return true;
                case ("System.Threading.Thread", "get_CurrentThread"): result = vm.GuestThread; return true;
                case ("System.Threading.Thread", "get_ManagedThreadId") when target is GuestThreadInfo thread: result = thread.Id; return true;
                case ("System.Threading.Thread", "GetDomainID"): result = 1; return true;
                case ("System.Threading.Thread", "get_Priority"): result = (int)ThreadPriority.Normal; return true;
                case ("System.Threading.Thread", "get_IsAlive") when target is GuestThreadInfo thread: result = thread.Entry is null; return true;
                case ("System.Threading.Thread", "MemoryBarrier"): Thread.MemoryBarrier(); return true;
                case ("System.Threading.Thread", "BeginCriticalRegion" or "EndCriticalRegion"): return true;
                case ("System.Threading.Thread", "Yield"): result = false; return true;
                case ("System.Threading.Thread", "Sleep") when args is [0]: return true;
                case ("System.Threading.Thread", "Sleep"): throw new VmFaultException("Blocking sleeps are unavailable on the synchronous mod thread.");
                case ("System.Threading.Monitor", _):
                    var key = args[0] ?? throw new ArgumentNullException("obj");
                    switch (method.Name)
                    {
                        case "IsEntered": result = vm.OwnsMonitor(key); return true;
                        case "Exit": vm.ExitMonitor(key); return true;
                        case "Enter" or "TryEnter":
                            var taken = args[^1] as VmReference;
                            if (taken?.Value is true)
                            {
                                throw new ArgumentException("lockTaken must initially be false.");
                            }

                            if (args.Length >= 2 && args[1] is int timeout && timeout < -1)
                            {
                                throw new ArgumentOutOfRangeException("millisecondsTimeout");
                            }

                            if (args.Length >= 2 && args[1] is TimeSpan span && (span.TotalMilliseconds < -1 || span.TotalMilliseconds > int.MaxValue))
                            {
                                throw new ArgumentOutOfRangeException("timeout");
                            }

                            vm.EnterMonitor(key);
                            if (taken != null)
                            {
                                taken.Value = true;
                            }

                            if (method.ReturnType.MetadataType == MetadataType.Boolean)
                            {
                                result = true;
                            }

                            return true;
                    }
                    break;
                case ("System.Diagnostics.Stopwatch", ".ctor"): result = new Stopwatch(); return true;
                case ("System.Diagnostics.Stopwatch", "StartNew"): result = Stopwatch.StartNew(); return true;
                case ("System.Diagnostics.Stopwatch", "GetTimestamp"): result = Stopwatch.GetTimestamp(); return true;
                case ("System.Diagnostics.Stopwatch", "GetElapsedTime"):
                    result = args.Length == 1 ? PortableHostCollections.GetElapsedTime((long)args[0]!) : PortableHostCollections.GetElapsedTime((long)args[0]!, (long)args[1]!);
                    return true;
                case ("System.Diagnostics.Stopwatch", _) when target is Stopwatch timer:
                    switch (method.Name)
                    {
                        case "Start": timer.Start(); break;
                        case "Stop": timer.Stop(); break;
                        case "Restart": timer.Restart(); break;
                        case "Reset": timer.Reset(); break;
                        case "get_Elapsed": result = timer.Elapsed; break;
                        case "get_ElapsedTicks": result = timer.ElapsedTicks; break;
                        case "get_ElapsedMilliseconds": result = timer.ElapsedMilliseconds; break;
                        case "get_IsRunning": result = timer.IsRunning; break;
                        default: return false;
                    }
                    return true;
            }
            return false;
        }
    }
}
