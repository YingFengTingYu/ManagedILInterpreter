using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string TaskCompletionSourceName = Tasks + "TaskCompletionSource";
        private const string TaskCanceledExceptionName = Tasks + "TaskCanceledException";
        private const string TaskCreationOptionsName = Tasks + "TaskCreationOptions";
        private const string TaskStatusName = Tasks + "TaskStatus";
        private const TaskCreationOptions CompletionSourceOptions =
            TaskCreationOptions.AttachedToParent | TaskCreationOptions.RunContinuationsAsynchronously;

        private sealed record GuestCompletionSource(TypeReference Type, GuestTask Task) : IFrameworkValue;

        private sealed class GuestTaskCanceledException(GuestTask task, object? token)
#if NETSTANDARD2_0
            : TaskCanceledException(CancellationCarrier(NativeCancellationToken(token))), ICancellationError, IFrameworkValue
#else
            : TaskCanceledException(CanceledMessage, null, NativeCancellationToken(token)), ICancellationError, IFrameworkValue
#endif
        {
#if NETSTANDARD2_0
            private static Task CancellationCarrier(CancellationToken token)
            {
                var source = new TaskCompletionSource<bool>();
                source.TrySetCanceled(token);
                return source.Task;
            }
#else
            private static readonly string CanceledMessage = new TaskCanceledException().Message;
#endif
            public TypeReference Type { get; } = new("System.Threading.Tasks", "TaskCanceledException", task.Type.Module, task.Type.Module.TypeSystem.CoreLibrary);
            public GuestTask GuestTask { get; } = task;
            public object TokenValue => token ?? CancellationToken.None;
        }

        private static bool IsTaskEnumType(TypeReference type) =>
            type.FullName is TaskCreationOptionsName or TaskStatusName or SourceFlagsName or SourceStatusName && TaskContractType(type);

        private static string? TaskEnumText(TypeReference type, int number, string? format) => type.FullName switch
        {
            TaskCreationOptionsName => ((TaskCreationOptions)number).ToString(format),
            TaskStatusName => ((TaskStatus)number).ToString(format),
            SourceFlagsName => ((System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags)number).ToString(format),
            SourceStatusName => ((System.Threading.Tasks.Sources.ValueTaskSourceStatus)number).ToString(format),
            _ => null
        };

        private static bool IsTaskCompletionSourceApi(MethodReference method)
        {
            if (!method.HasThis || method is MethodSpecification || method.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default)
            {
                return false;
            }

            var owner = method.DeclaringType;
            var generic = owner as GenericInstanceType;
            if (generic != null && generic.GenericArguments.Count != 1)
            {
                return false;
            }

            string suffix = generic == null ? "" : "`1";
            var parameters = method.Parameters;
            var output = method.ReturnType;
            bool ResultType(TypeReference type) => generic != null &&
                (type is GenericParameter { Type: GenericParameterType.Type, Position: 0 } || Matches(type, generic.GenericArguments[0]));
            bool TaskResultType(TypeReference type) => OpenName(type) == TaskName + suffix && TaskContractType(type) &&
                (generic == null || type is GenericInstanceType { GenericArguments.Count: 1 } instance && ResultType(instance.GenericArguments[0]));

            if (owner.FullName == TaskCanceledExceptionName)
            {
                return method.Name == "get_Task" && parameters.Count == 0 && TaskResultType(output);
            }
            if (OpenName(owner) != TaskCompletionSourceName + suffix)
            {
                return false;
            }

            bool State(TypeReference type) => type.FullName == "System.Object" && ScalarPlatformType(type);
            bool Options(TypeReference type) => type.FullName == TaskCreationOptionsName && TaskContractType(type);
            bool Void() => output.FullName == "System.Void" && ScalarPlatformType(output);
            if (method.Name == ".ctor")
            {
                return Void() && parameters switch
                {
                    [] => true,
                    [{ ParameterType: var value }] => State(value) || Options(value),
                    [{ ParameterType: var stateType }, { ParameterType: var optionsType }] => State(stateType) && Options(optionsType),
                    _ => false
                };
            }
            if (method.Name == "get_Task")
            {
                return parameters.Count == 0 && TaskResultType(output);
            }

            bool trySet = method.Name.StartsWith("Try", StringComparison.Ordinal);
            if (trySet ? output.FullName != "System.Boolean" || !ScalarPlatformType(output) : !Void())
            {
                return false;
            }

            return method.Name switch
            {
                "SetResult" or "TrySetResult" => generic == null ? parameters.Count == 0 :
                    parameters is [{ ParameterType: var result }] && ResultType(result),
                "SetCanceled" or "TrySetCanceled" => parameters.Count == 0 ||
                    parameters is [{ ParameterType: var token }] && IsCancellationToken(token),
                "SetException" or "TrySetException" => parameters is [{ ParameterType: var errors }] &&
                    (IsCompletionExceptionType(errors) || errors is GenericInstanceType { GenericArguments.Count: 1 } list &&
                        OpenName(list) == EnumerableName && ScalarPlatformType(list) && IsCompletionExceptionType(list.GenericArguments[0])),
                "SetFromTask" or "TrySetFromTask" => parameters is [{ ParameterType: var task }] && TaskResultType(task),
                _ => false
            };
        }

        private static bool IsCompletionExceptionType(TypeReference type) =>
            type.FullName == "System.Exception" && ScalarPlatformType(type);

        private static bool TryTaskCompletionSource(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (method.DeclaringType.FullName == TaskCanceledExceptionName && target is TaskCanceledException canceled)
            {
                result = (canceled as GuestTaskCanceledException)?.GuestTask;
                return true;
            }
            if (OpenName(method.DeclaringType) is not (TaskCompletionSourceName or TaskCompletionSourceName + "`1"))
            {
                return false;
            }
            if (construct && method.Name == ".ctor")
            {
                var type = method.DeclaringType;
                bool hasOptions = method.Parameters.Count != 0 && method.Parameters[^1].ParameterType.FullName == TaskCreationOptionsName;
                var options = hasOptions ? (TaskCreationOptions)(int)args[^1]! : TaskCreationOptions.None;
                if ((options & ~CompletionSourceOptions) != 0)
                {
                    throw new ArgumentOutOfRangeException("creationOptions");
                }

                object? state = args.Length > (hasOptions ? 1 : 0) ? args[0] : null;
                bool inlineAwaiters = (options & TaskCreationOptions.RunContinuationsAsynchronously) == 0;
                var promise = new GuestTask(TaskType(type), state, options, inlineAwaiters);
                promise.AttachToCurrentParent(vm);
                result = new GuestCompletionSource(type, promise);
                return true;
            }
            if (target is not GuestCompletionSource source)
            {
                return false;
            }

            var task = source.Task;
            if (method.Name == "get_Task")
            {
                result = task;
                return true;
            }

            // The CLR validates, and can enumerate, the input before trying to complete the task.
            // A guest iterator can complete the source while its exceptions are being collected.
            GuestTaskError[]? errors = null;
            GuestTask? completedTask = null;
            if (method.Name is "SetException" or "TrySetException")
            {
                errors = ReadCompletionErrors(vm, method.Parameters[0].ParameterType, args[0]);
            }
            else if (method.Name is "SetFromTask" or "TrySetFromTask")
            {
                PortableHostGuards.ThrowIfNull(args[0], "completedTask");
                completedTask = args[0] as GuestTask ?? throw new InvalidCastException();
                if (!completedTask.Completed)
                {
                    throw new ArgumentException("The task must already be completed.", "completedTask");
                }
            }

            bool trySet = method.Name.StartsWith("Try", StringComparison.Ordinal);
            if (task.Completed)
            {
                if (!trySet)
                {
                    throw new InvalidOperationException("The task is already complete.");
                }

                result = false;
                return true;
            }

            switch (method.Name)
            {
                case "SetResult":
                case "TrySetResult":
                    task.Finish(vm, args.Length == 0 ? null : CopyTaskResult(vm, task.Type, args[0]), null);
                    break;
                case "SetCanceled":
                case "TrySetCanceled":
                    task.FinishCanceled(vm, args.Length == 0 ? null : args[0]);
                    break;
                case "SetException":
                case "TrySetException":
                    task.FinishFaults(vm, errors!);
                    break;
                case "SetFromTask":
                case "TrySetFromTask":
                    task.CopyCompletionFrom(vm, completedTask!);
                    break;
                default:
                    return false;
            }

            if (trySet)
            {
                result = true;
            }
            return true;
        }

        private static GuestTaskError[] ReadCompletionErrors(ManagedVm vm, TypeReference parameter, object? value)
        {
            if (parameter is not GenericInstanceType list)
            {
                PortableHostGuards.ThrowIfNull(value, "exception");
                if (!vm.IsInstance(value, parameter, GenericContext.Empty))
                {
                    throw new InvalidCastException();
                }

                return [new GuestTaskError(value, vm.ExceptionTrace(value))];
            }

            PortableHostGuards.ThrowIfNull(value, "exceptions");
            var element = list.GenericArguments[0];
            var errors = new List<object>();
            foreach (var error in LinqSource(vm, list, element, value))
            {
                vm.Tick();
                CheckLength(errors.Count + 1);
                if (error == null)
                {
                    throw new ArgumentException("The exception collection contains a null element.", "exceptions");
                }
                if (!vm.IsInstance(error, element, GenericContext.Empty))
                {
                    throw new InvalidCastException();
                }

                errors.Add(error);
            }
            if (errors.Count == 0)
            {
                throw new ArgumentException("The exception collection is empty.", "exceptions");
            }

            return errors.Select(error => new GuestTaskError(error, vm.ExceptionTrace(error))).ToArray();
        }
    }
}
