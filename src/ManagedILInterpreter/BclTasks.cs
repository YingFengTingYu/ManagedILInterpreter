using System.Runtime.CompilerServices;
using Mono.Cecil;
using SourceStatus = System.Threading.Tasks.Sources.ValueTaskSourceStatus;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly LinkedList<Action> continuations = new();
        private readonly Stack<Func<bool>> taskCompletionWork = new();
        private bool reenterTaskCompletionWork;

        internal void NotifyTaskCompletion(Func<bool> advance)
        {
            int previous = taskCompletionWork.Count;
            taskCompletionWork.Push(advance);
            if (previous != 0 && !reenterTaskCompletionWork)
            {
                return;
            }

            // Propagate through nested task joins without consuming the host call stack.
            bool reenter = reenterTaskCompletionWork;
            reenterTaskCompletionWork = false;
            try
            {
                while (taskCompletionWork.Count > previous)
                {
                    var next = taskCompletionWork.Peek();
                    if (!next())
                    {
                        taskCompletionWork.Pop();
                    }
                }
            }
            finally
            {
                while (taskCompletionWork.Count > previous)
                {
                    taskCompletionWork.Pop();
                }
                reenterTaskCompletionWork = reenter;
            }
        }

        internal void RunTaskContinuation(Action continuation)
        {
            if (depth >= limits.MaximumCallDepth / 2 || !HasExecutionStack)
            {
                PostContinuation(continuation);
                return;
            }

            Tick();
            bool reenter = reenterTaskCompletionWork;
            reenterTaskCompletionWork = true;
            try
            {
                continuation();
            }
            finally
            {
                reenterTaskCompletionWork = reenter;
            }
        }

        internal void PostContinuation(Action continuation) => EnqueueWork(continuation);

        private bool dispatchingWork;

        internal LinkedListNode<Action> EnqueueWork(Action continuation, bool preferLocal = false)
        {
            Tick();
            if (continuations.Count >= 4096)
            {
                throw new VmLimitException("Mod continuation queue limit exceeded.");
            }

            var callback = CaptureContinuationScope(continuation);
            var work = preferLocal && dispatchingWork ? continuations.AddFirst(callback) : continuations.AddLast(callback);
            SignalWork();
            return work;
        }

        internal Action CaptureContinuationScope(Action continuation) => HostCallsSuppressed
            ? () => WithoutHostCalls(continuation) : continuation;

        internal void ExecuteWork(LinkedListNode<Action> work)
        {
            Tick();
            continuations.Remove(work);
            work.Value();
        }

        internal bool RunPendingWork(int maxCallbacks)
        {
            PortableHostGuards.ThrowIfNegativeOrZero(maxCallbacks);
            if (depth != 0) throw new InvalidOperationException("Cannot pump a running guest call.");
            BeginTurn();
            depth++;
            dispatchingWork = true;
            try
            {
#if MANAGEDIL_FRAME_TIMER_PROBE
                int firstCallback = frameTimers.Pump(maxCallbacks);
#else
                const int firstCallback = 0;
#endif
                for (int i = firstCallback; i < maxCallbacks; i++)
                {
                    if (SettleHostTask()) continue;
                    if (continuations.First is not { } next) break;
                    ExecuteWork(next);
                }
#if MANAGEDIL_FRAME_TIMER_PROBE
                if (frameTimers.HasPending) return true;
#endif
                return continuations.Count != 0 || hostTasks.Count != 0;
            }
            catch (Exception error)
            {
                PublishExceptionTrace(error);
                throw;
            }
            finally { dispatchingWork = false; depth--; }
        }
    }

    internal static partial class ManagedBcl
    {
        private const string Tasks = "System.Threading.Tasks.";
        private const string Compiler = "System.Runtime.CompilerServices.";
        private const string TaskName = Tasks + "Task", ValueTaskName = Tasks + "ValueTask";
        private const string BuilderName = Compiler + "AsyncTaskMethodBuilder", ValueBuilderName = Compiler + "AsyncValueTaskMethodBuilder";
        private const string AwaiterName = Compiler + "TaskAwaiter", ValueAwaiterName = Compiler + "ValueTaskAwaiter";
        private const string YieldName = Compiler + "YieldAwaitable", YieldAwaiterName = YieldName + "/YieldAwaiter";
        private static readonly ConditionalWeakTable<ManagedVm, ManagedVm.AssemblyTypeCache<(string Type, int Value), GuestTask>> TaskResults = new();
        private sealed record TaskService(TypeReference Type) : IFrameworkValue;
        private sealed class TaskServices
        {
            internal TaskService? Clock;
            internal TaskService? Factory;
            internal TaskService? Scheduler;
            internal GuestTask? Executing;
        }
        private static readonly ConditionalWeakTable<ManagedVm, TaskServices> Services = new();

        private readonly record struct GuestTaskError(object Value, GuestStackTrace? Trace);

        private sealed partial class GuestTask(TypeReference type, object? asyncState = null, TaskCreationOptions options = TaskCreationOptions.None,
            bool inlineAwaiters = false)
            : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public object? AsyncState { get; } = asyncState;
            public TaskCreationOptions CreationOptions { get; private set; } = options;

            internal void CancelDelay(ManagedVm vm, object token)
            {
                CreationOptions |= TaskCreationOptions.RunContinuationsAsynchronously;
                FinishCanceled(vm, token);
            }
            public bool Completed { get; private set; }
            public bool Canceled { get; private set; }
            public object? Result { get; private set; }
            public bool Succeeded => Completed && !Canceled && Faults.Length == 0;
            public GuestTaskError[] Faults { get; private set; } = [];
            private GuestTaskError? cancellationError;
            private object? cancellationToken;
            private List<Action>? continuations;
            private LinkedList<Action<GuestTask>>? completionObservers;
            private bool inlineAwaiterRegistered;

            public void OnCompleted(ManagedVm vm, Action callback)
            {
                if (Completed) { vm.PostContinuation(callback); return; }
                callback = vm.CaptureContinuationScope(callback);
                if (inlineAwaiters && !inlineAwaiterRegistered)
                {
                    ObserveCompletion(_ =>
                    {
                        if ((CreationOptions & TaskCreationOptions.RunContinuationsAsynchronously) != 0) vm.PostContinuation(callback);
                        else vm.RunTaskContinuation(callback);
                    });
                    inlineAwaiterRegistered = true;
                    return;
                }

                continuations ??= [];
                CheckContinuationLimit();
                continuations.Add(callback);
            }

            // Internal task combinators observe settlement before control returns to guest code.
            public LinkedListNode<Action<GuestTask>> ObserveCompletion(Action<GuestTask> callback)
            {
                CheckContinuationLimit();
                completionObservers ??= new();
                return completionObservers.AddLast(callback);
            }

            private void CheckContinuationLimit()
            {
                if ((continuations?.Count ?? 0) + (completionObservers?.Count ?? 0) >= 4096)
                {
                    throw new VmLimitException("Too many continuations on one mod task.");
                }
            }

            public void Finish(ManagedVm vm, object? value, object? error, bool canceled = false)
            {
                var captured = error == null ? (GuestTaskError?)null : new GuestTaskError(error, vm.ExceptionTrace(error));
                var cause = CancellationError(error);
                Complete(vm, value, !canceled && captured is { } fault ? [fault] : [], canceled,
                    canceled ? captured : null, cause == null ? null : CancellationErrorToken(cause));
            }

            public void SetAsyncException(ManagedVm vm, object error)
            {
                bool canceled = error is OperationCanceledException || error is GuestObject &&
                    vm.IsInstance(error, new TypeReference("System", "OperationCanceledException", Type.Module, Type.Module.TypeSystem.CoreLibrary),
                        GenericContext.Empty);
                Finish(vm, null, error, canceled);
            }

            public void FinishFaults(ManagedVm vm, GuestTaskError[] faults) => Complete(vm, null, faults, false, null, default);

            public void FinishCanceled(ManagedVm vm, object? token) => Complete(vm, null, [], true, null, token);

            public void CopyCompletionFrom(ManagedVm vm, GuestTask source) =>
                Complete(vm, source.Succeeded ? CopyTaskResult(vm, Type, source.Result) : null, source.Faults,
                    source.Canceled, source.cancellationError, source.cancellationToken);

            private void Complete(ManagedVm vm, object? value, GuestTaskError[] faults, bool canceled,
                GuestTaskError? canceledError, object? token)
            {
                if (Completed)
                {
                    throw new InvalidOperationException("The task is already complete.");
                }

                Result = value;
                Faults = faults;
                Canceled = canceled;
                cancellationError = canceledError;
                cancellationToken = token;
                Completed = true;
                vm.SignalWork();
                ClearStateMachine();
                if (continuations != null)
                {
                    foreach (var callback in continuations)
                    {
                        vm.PostContinuation(callback);
                    }

                    continuations = null;
                }

                if (completionObservers is { Count: > 0 } observers)
                {
                    completionObservers = null;
                    vm.NotifyTaskCompletion(() =>
                    {
                        if (observers.First is not { } next)
                        {
                            return false;
                        }

                        observers.RemoveFirst();
                        vm.Tick();
                        next.Value(this);
                        return true;
                    });
                }
            }

            public AggregateException? GetAggregateException(ManagedVm vm)
            {
                if (Faults.Length == 0)
                {
                    return null;
                }

                var errors = new Exception[Faults.Length];
                for (int i = 0; i < errors.Length; i++)
                {
                    vm.Tick();
                    errors[i] = AsException(Faults[i].Value)!;
                }
                return AggregateErrors(vm, null, errors);
            }

            internal Action? StartAction { get; set; }
            internal LinkedListNode<Action>? ScheduledWork { get; set; }
            internal TaskStatus PendingStatus { get; set; } = TaskStatus.WaitingForActivation;

            private void TryInline(ManagedVm vm)
            {
                if (ScheduledWork?.List != null) vm.ExecuteWork(ScheduledWork);
            }

            public object? Read(ManagedVm vm, bool aggregate)
            {
                if (!Completed)
                {
                    TryInline(vm);
                    if (!Completed) throw new PlatformNotSupportedException("The guest thread cannot block on an incomplete task.");
                }

                return ReadCompleted(vm, aggregate);
            }

            public object? ReadCompleted(ManagedVm vm, bool aggregate, bool returnsValue = true)
            {
                if (!Completed)
                {
                    throw new VmFaultException("The mod task resumed before its awaited task completed.");
                }

                if (Canceled)
                {
                    if (aggregate)
                    {
                        throw AggregateErrors(vm, null, [new GuestTaskCanceledException(this, cancellationToken)]);
                    }

                    throw new RestoredGuestException(cancellationError is { } original ? AsException(original.Value)! :
                        new GuestTaskCanceledException(this, cancellationToken), cancellationError?.Trace);
                }

                if (Faults.Length != 0)
                {
                    if (aggregate)
                    {
                        if (parent != null && Services.GetOrCreateValue(vm).Executing == parent) observedByParent = true;
                        throw GetAggregateException(vm)!;
                    }

                    throw new RestoredGuestException(AsException(Faults[0].Value)!, Faults[0].Trace);
                }

                return returnsValue ? CopyTaskResult(vm, Type, Result) : null;
            }
        }

        private static GuestTask CompletedGuestTask(ManagedVm vm, TypeReference type)
        {
            return CachedGuestTask(vm, type, null, 0);
        }

        private static GuestTask SuccessfulGuestTask(ManagedVm vm, TypeReference type, object? result)
        {
            if (type is not GenericInstanceType generic)
            {
                return CompletedGuestTask(vm, type);
            }

            GuestTask Create()
            {
                var completed = new GuestTask(type);
                completed.Finish(vm, CopyTaskResult(vm, type, result), null);
                return completed;
            }

            if (!TryGetTaskResultCacheKey(generic.GenericArguments[0], result, out int value))
            {
                return Create();
            }

            return CachedGuestTask(vm, type, result, value);
        }

        private static GuestTask CachedGuestTask(ManagedVm vm, TypeReference type, object? result, int value)
        {
            var descriptor = CacheFrameworkDescriptor(type);
            var cache = TaskResults.GetOrCreateValue(vm).For(descriptor);
            var key = (ManagedVm.TypeKey(descriptor), value);
            if (!cache.TryGetValue(key, out var task))
            {
                task = new GuestTask(descriptor);
                task.Finish(vm, CopyTaskResult(vm, descriptor, result), null);
                if (cache.Count < 4096 || type is not GenericInstanceType)
                {
                    cache.Add(key, task);
                }
            }

            return task;
        }

        private static bool TryGetTaskResultCacheKey(TypeReference type, object? result, out int value)
        {
            // The result cache is keyed by declared T, so boxing a scalar into Task<object> still creates a new task.
            value = 0;
            if (result == null)
            {
                return true;
            }
            if (type.MetadataType == MetadataType.Boolean && result is bool flag)
            {
                value = flag ? 1 : 0;
                return true;
            }
            if (type.MetadataType == MetadataType.Int32 && result is int number)
            {
                value = number;
                return number is >= -1 and <= 8;
            }

            return type.MetadataType switch
            {
                MetadataType.Byte => result is (byte)0,
                MetadataType.SByte => result is (sbyte)0,
                MetadataType.Char => result is '\0',
                MetadataType.Int16 => result is (short)0,
                MetadataType.UInt16 => result is (ushort)0,
                MetadataType.UInt32 => result is 0U,
                MetadataType.Int64 => result is 0L,
                MetadataType.UInt64 => result is 0UL,
                MetadataType.IntPtr => result is (nint)0,
                MetadataType.UIntPtr => result is (nuint)0,
                MetadataType.Single => result is float single && PortableBitConverter.SingleToInt32Bits(single) == 0,
                MetadataType.Double => result is double dbl && BitConverter.DoubleToInt64Bits(dbl) == 0,
                _ => false
            };
        }

        private sealed class GuestBuilder(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            private GuestTask? task;
            public GuestTask Task => task ??= new GuestTask(TaskType(Type));
            public GuestBuilder Copy() => new(Type) { task = task };
        }

        private sealed record GuestAwaitable(TypeReference Type, GuestTask? Task, object? Result,
            ValueTaskSourceHandle? Source = null, bool UseSchedulingContext = true) : IFrameworkValue;

        private static object? CopyTaskResult(ManagedVm vm, TypeReference type, object? value) =>
            type is GenericInstanceType generic ? CopyElement(vm, generic.GenericArguments[0], value) : null;

        private static TypeReference TaskType(TypeReference source)
        {
            var module = source.Module;
            if (source is not GenericInstanceType generic)
            {
                return new TypeReference("System.Threading.Tasks", "Task", module, module.TypeSystem.CoreLibrary);
            }

            var task = new GenericInstanceType(new TypeReference("System.Threading.Tasks", "Task`1", module, module.TypeSystem.CoreLibrary));
            task.GenericArguments.Add(generic.GenericArguments[0]);
            return task;
        }

        internal static object? DefaultTaskValue(ManagedVm vm, TypeReference type)
        {
            if (!TaskContractType(type))
            {
                return null;
            }

            return OpenName(type) switch
            {
                TaskCreationOptionsName or TaskStatusName or SourceFlagsName or SourceStatusName => 0,
                BuilderName or BuilderName + "`1" or ValueBuilderName or ValueBuilderName + "`1" or IteratorBuilderName => new GuestBuilder(type),
                SourceCoreName => new ValueTaskSourceCore(type),
                ValueTaskName + "`1" or ValueAwaiterName + "`1" or ConfigValueTask + "`1" or ConfigValueTask + "`1/ConfiguredValueTaskAwaiter" =>
                    new GuestAwaitable(type, null, vm.Default(((GenericInstanceType)type).GenericArguments[0], GenericContext.Empty)),
                ValueTaskName or YieldName or YieldAwaiterName or AwaiterName or AwaiterName + "`1" or ValueAwaiterName =>
                    new GuestAwaitable(type, null, null),
                ConfigTask or ConfigTask + "`1" or ConfigTask + "/ConfiguredTaskAwaiter" or ConfigTask + "`1/ConfiguredTaskAwaiter" or
                    ConfigValueTask or ConfigValueTask + "/ConfiguredValueTaskAwaiter" => new GuestAwaitable(type, null, null),
                _ => null
            };
        }

        private static bool TaskContractType(TypeReference type)
        {
            var scope = PackageAssemblies.Scope(type);
            return scope.Name is "System.Runtime" or "System.Private.CoreLib" or "mscorlib" or "netstandard" or
                "System.Threading.Tasks" or "System.Threading.Tasks.Extensions" && PackageAssemblies.IsFramework(scope);
        }

        private static bool TryTask(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!IsTaskApi(method))
            {
                return false;
            }

            string owner = OpenName(method.DeclaringType), name = method.Name;
            var type = method.DeclaringType;
            if (owner == TimeProviderName)
            {
                result = Services.GetOrCreateValue(vm).Clock ??= new TaskService(type);
                return true;
            }
            if (owner == TaskName && name == "get_Factory")
            {
                result = Services.GetOrCreateValue(vm).Factory ??= new TaskService(method.ReturnType);
                return true;
            }
            if (owner == Tasks + "TaskScheduler" && name is "get_Default" or "get_Current")
            {
                result = Services.GetOrCreateValue(vm).Scheduler ??= new TaskService(method.ReturnType);
                return true;
            }
            if (owner == Tasks + "TaskFactory" && name == "StartNew" && target is TaskService)
            {
                result = StartFactoryTask(vm, method, args);
                return true;
            }
            if (owner == SourceCoreName && target is ValueTaskSourceCore core) return core.Invoke(vm, method, args, out result);
            if (IsTaskCompletionSourceApi(method))
            {
                return TryTaskCompletionSource(vm, method, target, args, construct, out result);
            }

            if (owner is BuilderName or BuilderName + "`1" or ValueBuilderName or ValueBuilderName + "`1" or IteratorBuilderName)
            {
                if (name == "Create") { result = new GuestBuilder(type); return true; }
                if (target is not GuestBuilder builder)
                {
                    return false;
                }

                switch (name)
                {
                    case "get_Task":
                        result = owner.StartsWith(ValueBuilderName, StringComparison.Ordinal)
                            ? new GuestAwaitable(method.ReturnType, builder.Task, null) : builder.Task;
                        return true;
                    case "SetResult":
                    case "Complete":
                        var task = builder.Task;
                        task.Finish(vm, args.Length == 0 ? null : CopyTaskResult(vm, task.Type, args[0]), null);
                        return true;
                    case "SetException":
                        builder.Task.SetAsyncException(vm, args[0] ?? throw new ArgumentNullException("exception"));
                        return true;
                    case "Start":
                    case "MoveNext":
                        _ = builder.Task; // The first suspended copy must share the caller's completion state.
                        MoveNext(vm, CompilerContract(method.Module, "IAsyncStateMachine"), (VmReference)args[0]!); return true;
                    case "SetStateMachine":
                        PortableHostGuards.ThrowIfNull(args[0]); return true;
                    case "AwaitOnCompleted":
                    case "AwaitUnsafeOnCompleted":
                        builder.Task.Await(vm, (GenericInstanceMethod)method, (VmReference)args[0]!, (VmReference)args[1]!);
                        return true;
                }
            }
            if (!method.HasThis && owner is TaskName or ValueTaskName)
            {
                bool wrapsValue = owner == ValueTaskName;
                var returns = method.ReturnType;
                if (name == "Delay") { result = DelayTask(vm, method, args); return true; }
                if (name == "Run")
                {
                    result = QueueTask(vm, method, args);
                    return true;
                }
                if (name is "WhenAll" or "WhenAny")
                {
                    result = CombineTasks(vm, method, args);
                    return true;
                }
                if (name == "get_CompletedTask")
                {
                    result = wrapsValue ? new GuestAwaitable(returns, null, null) : CompletedGuestTask(vm, returns);
                    return true;
                }
                if (name == "FromResult")
                {
                    result = wrapsValue ? new GuestAwaitable(returns, null, CopyTaskResult(vm, returns, args[0])) :
                        SuccessfulGuestTask(vm, returns, args[0]);
                    return true;
                }
                if (name is "FromException" or "FromCanceled")
                {
                    var created = new GuestTask(wrapsValue ? TaskType(returns) : returns);
                    if (name == "FromCanceled")
                    {
                        var token = args[0]!;
                        if (!CancellationRequested(token))
                        {
                            throw new ArgumentOutOfRangeException("cancellationToken");
                        }

                        created.FinishCanceled(vm, token);
                    }
                    else
                    {
                        created.Finish(vm, null, args[0] ?? throw new ArgumentNullException("exception"));
                    }

                    result = wrapsValue ? new GuestAwaitable(returns, created, null) : created;
                    return true;
                }
                if (name == "Yield") { result = new GuestAwaitable(method.ReturnType, null, null); return true; }
            }
            if (owner is TaskName or TaskName + "`1")
            {
                if (construct && name == ".ctor")
                {
                    var action = args[0] as BclDelegate ?? throw new ArgumentNullException("action");
                    var created = new GuestTask(type, args.Length == 2 ? args[1] : null, inlineAwaiters: true)
                        { PendingStatus = TaskStatus.Created };
                    created.StartAction = () => ScheduleTask(vm, created, action, args.Length == 2 ? [args[1]] : [], CancellationToken.None, false);
                    result = created;
                    return true;
                }
                if (target is not GuestTask task)
                {
                    return false;
                }

                switch (name)
                {
                    case "Start":
                        var start = task.StartAction ?? throw new InvalidOperationException("This task cannot be started.");
                        start();
                        task.StartAction = null;
                        return true;
                    case "get_Result": result = task.Read(vm, true); return true;
                    case "Wait":
                        int timeout = args.Length == 0 ? Timeout.Infinite : (int)args[0]!;
                        PortableHostGuards.ThrowIfLessThan(timeout, Timeout.Infinite, "millisecondsTimeout");
                        if (timeout != Timeout.Infinite && !task.Completed)
                        {
                            vm.WaitForGuestTimeout(timeout);
                            result = false;
                            return true;
                        }
                        task.Read(vm, true);
                        result = args.Length == 0 ? null : true;
                        return true;
                    case "get_IsCompleted": result = task.Completed; return true;
                    case "get_IsCompletedSuccessfully": result = task.Succeeded; return true;
                    case "get_IsFaulted": result = task.Faults.Length != 0; return true;
                    case "get_IsCanceled": result = task.Canceled; return true;
                    case "get_AsyncState": result = task.AsyncState; return true;
                    case "get_CreationOptions": result = (int)task.CreationOptions; return true;
                    case "get_Status":
                        result = (int)(!task.Completed ? task.PendingStatus : task.Canceled ? TaskStatus.Canceled :
                        task.Faults.Length != 0 ? TaskStatus.Faulted : TaskStatus.RanToCompletion); return true;
                    case "get_Exception": result = task.GetAggregateException(vm); return true;
                    case "GetAwaiter": case "ConfigureAwait": result = new GuestAwaitable(method.ReturnType, task, null); return true;
                    default: return false;
                }
            }
            if (name == ".ctor" && owner is ValueTaskName or ValueTaskName + "`1")
            {
                bool wrap = OpenName(method.Parameters[0].ParameterType) is TaskName or TaskName + "`1" &&
                    (type is not GenericInstanceType instance || !Matches(instance.GenericArguments[0], method.Parameters[0].ParameterType));
                var wrapped = wrap ? args[0] as GuestTask ?? throw new ArgumentNullException("task") : null;
                var value = args.Length == 2
                    ? new GuestAwaitable(type, null, null, new GuestValueTaskSource(method.Parameters[0].ParameterType,
                        args[0] ?? throw new ArgumentNullException("source"), (short)args[1]!))
                    : new GuestAwaitable(type, wrapped, wrap ? null : CopyTaskResult(vm, type, args[0]));
                if (construct)
                {
                    result = value;
                }
                else if (target is VmReference address)
                {
                    address.Value = value;
                }
                else
                {
                    return false;
                }

                return true;
            }
            if (target is not GuestAwaitable current)
            {
                return false;
            }

            var currentOwner = OpenName(current.Type);
            if (owner is NotifyCompletionName or CriticalNotifyCompletionName && !IsTaskAwaiterType(currentOwner))
            {
                return false;
            }

            if (current.Task == null && currentOwner is AwaiterName or AwaiterName + "`1" or ConfigTask + "/ConfiguredTaskAwaiter" or ConfigTask + "`1/ConfiguredTaskAwaiter")
            {
                throw new NullReferenceException();
            }

            switch (name)
            {
                case "GetAwaiter":
                    result = current with { Type = method.ReturnType }; return true;
                case "ConfigureAwait":
                    result = current with { Type = method.ReturnType, UseSchedulingContext = (bool)args[0]! }; return true;
                case "get_IsCompleted":
                case "get_IsCompletedSuccessfully":
                    if (current.Source is { } statusSource)
                    {
                        var status = statusSource.Status(vm);
                        result = name == "get_IsCompleted" ? status != SourceStatus.Pending : status == SourceStatus.Succeeded;
                        return true;
                    }
                    result = owner == YieldAwaiterName ? false : current.Task?.Completed ?? true;
                    if (name == "get_IsCompletedSuccessfully" && current.Task is { Succeeded: false })
                    {
                        result = false;
                    }

                    return true;
                case "get_IsFaulted": result = current.Source is { } fault ? fault.Status(vm) == SourceStatus.Faulted : current.Task is { Faults.Length: > 0 }; return true;
                case "get_IsCanceled": result = current.Source is { } cancel ? cancel.Status(vm) == SourceStatus.Canceled : current.Task?.Canceled ?? false; return true;
                case "get_Result":
                case "GetResult":
                    if (current.Source != null)
                    {
                        result = current.Source.Result(vm);
                    }
                    else if (current.Task != null)
                    {
                        result = current.Task.Read(vm, false);
                    }
                    else
                    {
                        result = CopyTaskResult(vm, type, current.Result);
                    }

                    return true;
                case "AsTask":
                    result = current.Source?.AsTask(vm, method.ReturnType) ?? current.Task ?? SuccessfulGuestTask(vm, method.ReturnType, current.Result); return true;
                case "Preserve":
                    result = current.Source is { } backing ? new GuestAwaitable(type, backing.AsTask(vm, TaskType(type)), null) : current;
                    return true;
                case "OnCompleted":
                case "UnsafeOnCompleted":
                    var callback = args[0] as BclDelegate ?? throw new ArgumentNullException("continuation");
                    Schedule(vm, current, () => InvokeDelegate(vm, callback, []), name == "OnCompleted", callback); return true;
                default: return false;
            }
        }

        private static void Schedule(ManagedVm vm, GuestAwaitable source, Action action, bool flow = false, BclDelegate? state = null)
        {
            if (source.Source != null)
            {
                source.Source.RegisterAwait(vm, action, source.UseSchedulingContext, flow, state);
            }
            else if (source.Task != null)
            {
                source.Task.OnCompleted(vm, action);
            }
            else
            {
                vm.PostContinuation(action);
            }
        }

        private static void MoveNext(ManagedVm vm, TypeReference contract, VmReference state)
        {
            var receiver = state.Value ?? throw new ArgumentNullException("stateMachine");
            if (!vm.IsInstance(receiver, contract, GenericContext.Empty))
            {
                throw new InvalidCastException("Expected an async state machine.");
            }

            var move = new MethodReference("MoveNext", contract.Module.TypeSystem.Void, contract) { HasThis = true };
            vm.Call(move, GenericContext.Empty, receiver is GuestObject { IsStruct: true } ? state : receiver, [], true);
        }
    }
}
