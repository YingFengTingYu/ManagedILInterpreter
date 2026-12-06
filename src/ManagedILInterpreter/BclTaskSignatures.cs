using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ConfigTask = Compiler + "ConfiguredTaskAwaitable", ConfigValueTask = Compiler + "ConfiguredValueTaskAwaitable";
        internal const string NotifyCompletionName = Compiler + "INotifyCompletion";
        internal const string CriticalNotifyCompletionName = Compiler + "ICriticalNotifyCompletion";

        internal static bool IsTaskAwaiterType(string name) => name is AwaiterName or AwaiterName + "`1"
            or ValueAwaiterName or ValueAwaiterName + "`1" or YieldAwaiterName
            or ConfigTask + "/ConfiguredTaskAwaiter" or ConfigTask + "`1/ConfiguredTaskAwaiter"
            or ConfigValueTask + "/ConfiguredValueTaskAwaiter" or ConfigValueTask + "`1/ConfiguredValueTaskAwaiter";

        internal static bool IsTaskApi(MethodReference method)
        {
            var type = method.DeclaringType;
            if (IsSystemTimeProviderGetter(method)) return true;
            if (type.GetElementType().Namespace is not ("System.Threading.Tasks" or "System.Threading.Tasks.Sources" or "System.Runtime.CompilerServices") &&
                type.GetElementType().DeclaringType?.Namespace != "System.Runtime.CompilerServices")
            {
                return false;
            }

            if (!TaskContractType(type) || method.ExplicitThis ||
                            method.CallingConvention is not (MethodCallingConvention.Default or MethodCallingConvention.Generic))
            {
                return false;
            }

            if (IsTaskCompletionSourceApi(method))
            {
                return true;
            }

            string owner = OpenName(type);
            var generic = type as GenericInstanceType;
            if (generic != null && generic.GenericArguments.Count != 1)
            {
                return false;
            }

            string suffix = generic == null ? "" : "`1";
            var methodArgs = (method as GenericInstanceMethod)?.GenericArguments;
            int arity = methodArgs?.Count ?? 0;
            var p = method.Parameters;
            var r = method.ReturnType;
            bool Ret(string text) => r.FullName == text && ScalarPlatformType(r);
            bool Slot(TypeReference t) => generic != null && (t is GenericParameter { Type: GenericParameterType.Type, Position: 0 } ||
                Matches(t, generic.GenericArguments[0]));
            bool MethodSlot(TypeReference t, int index) => methodArgs != null && (t is GenericParameter g ?
                g.Type == GenericParameterType.Method && g.Position == index : Matches(t, methodArgs[index]));
            bool SameOwnerArg(TypeReference value, string open) => OpenName(value) == open + suffix && TaskContractType(value) &&
                (generic == null || value is GenericInstanceType { GenericArguments.Count: 1 } instance && Slot(instance.GenericArguments[0]));
            bool NoArgs() => p.Count == 0 && arity == 0;
            if (owner == Tasks + "TaskScheduler")
                return method.Name == "get_Default" && !method.HasThis && NoArgs() && Matches(r, type);
            if (owner == Tasks + "TaskFactory")
                return method.HasThis && method.Name == "StartNew" && arity == 1 && p.Count == 5 &&
                    r is GenericInstanceType { GenericArguments: [var resultType] } taskResult &&
                    OpenName(taskResult) == TaskName + "`1" && TaskContractType(taskResult) && MethodSlot(resultType, 0) &&
                    p[0].ParameterType is GenericInstanceType { GenericArguments: [var stateType, var functionResult] } function &&
                    OpenName(function) == "System.Func`2" && ScalarPlatformType(function.ElementType) &&
                    stateType.MetadataType == MetadataType.Object && MethodSlot(functionResult, 0) &&
                    p[1].ParameterType.MetadataType == MetadataType.Object && IsCancellationToken(p[2].ParameterType) &&
                    p[3].ParameterType.FullName == Tasks + "TaskCreationOptions" && TaskContractType(p[3].ParameterType) &&
                    p[4].ParameterType.FullName == Tasks + "TaskScheduler" && TaskContractType(p[4].ParameterType);
            if (owner == IteratorBuilderName)
            {
                return method.Name switch
                {
                    "Create" => !method.HasThis && NoArgs() && r.FullName == IteratorBuilderName && TaskContractType(r),
                    "Complete" => method.HasThis && NoArgs() && Ret("System.Void"),
                    "MoveNext" => method.HasThis && arity == 1 && Ret("System.Void") &&
                        p is [{ ParameterType: ByReferenceType state }] && MethodSlot(state.ElementType, 0),
                    "AwaitOnCompleted" or "AwaitUnsafeOnCompleted" => method.HasThis && arity == 2 && Ret("System.Void") &&
                        p is [{ ParameterType: ByReferenceType awaiter }, { ParameterType: ByReferenceType state }] &&
                        MethodSlot(awaiter.ElementType, 0) && MethodSlot(state.ElementType, 1),
                    _ => false
                };
            }
            if (owner is SourceCoreName or SourceName or SourceName + "`1")
            {
                if (!method.HasThis || arity != 0) return false;
                bool Token(int index) => p[index].ParameterType.MetadataType == MetadataType.Int16 && TaskContractType(p[index].ParameterType);
                bool core = owner == SourceCoreName;
                return method.Name switch
                {
                    "GetStatus" => p.Count == 1 && Token(0) && r.FullName == SourceStatusName && TaskContractType(r),
                    "GetResult" => p.Count == 1 && Token(0) && (generic == null ? Ret("System.Void") : Slot(r)),
                    "OnCompleted" => p.Count == 4 && Ret("System.Void") && Token(2) &&
                        IsFrameworkGeneric(p[0].ParameterType, "System.Action`1", type.Module.TypeSystem.Object) &&
                        CapabilityType(p[1].ParameterType, "System.Object") && p[3].ParameterType.FullName == SourceFlagsName && TaskContractType(p[3].ParameterType),
                    "Reset" => core && NoArgs() && Ret("System.Void"),
                    "get_Version" => core && NoArgs() && Ret("System.Int16"),
                    "get_RunContinuationsAsynchronously" => core && NoArgs() && Ret("System.Boolean"),
                    "set_RunContinuationsAsynchronously" => core && p.Count == 1 && Ret("System.Void") && CapabilityType(p[0].ParameterType, "System.Boolean"),
                    "SetResult" => core && p.Count == 1 && Ret("System.Void") && Slot(p[0].ParameterType),
                    "SetException" => core && p.Count == 1 && Ret("System.Void") && CapabilityType(p[0].ParameterType, "System.Exception"),
                    _ => false
                };
            }
            if (owner is BuilderName or BuilderName + "`1" or ValueBuilderName or ValueBuilderName + "`1")
            {
                if (method.Name == "Create")
                {
                    return !method.HasThis && NoArgs() && SameOwnerArg(r, generic == null ? owner : owner[..^2]);
                }

                if (!method.HasThis)
                {
                    return false;
                }

                return method.Name switch
                {
                    "get_Task" => NoArgs() && SameOwnerArg(r, owner.StartsWith(ValueBuilderName, StringComparison.Ordinal) ? ValueTaskName : TaskName),
                    "SetResult" => arity == 0 && Ret("System.Void") && (generic == null ? p.Count == 0 : p.Count == 1 && Slot(p[0].ParameterType)),
                    "SetException" => arity == 0 && Ret("System.Void") && p is [{ ParameterType.FullName: "System.Exception" }] && ScalarPlatformType(p[0].ParameterType),
                    "SetStateMachine" => arity == 0 && Ret("System.Void") && p is [{ ParameterType.FullName: Compiler + "IAsyncStateMachine" }] && TaskContractType(p[0].ParameterType),
                    "Start" => arity == 1 && Ret("System.Void") && p is [{ ParameterType: ByReferenceType state }] && MethodSlot(state.ElementType, 0),
                    "AwaitOnCompleted" or "AwaitUnsafeOnCompleted" => arity == 2 && Ret("System.Void") &&
                        p is [{ ParameterType: ByReferenceType awaiter }, { ParameterType: ByReferenceType state }] &&
                        MethodSlot(awaiter.ElementType, 0) && MethodSlot(state.ElementType, 1),
                    _ => false
                };
            }
            if (!method.HasThis && owner is TaskName or ValueTaskName)
            {
                bool ReturnsFactoryTask() => arity == 1 && r is GenericInstanceType { GenericArguments.Count: 1 } task &&
                    OpenName(task) == owner + "`1" && TaskContractType(task) && MethodSlot(task.GenericArguments[0], 0);
                return method.Name switch
                {
                    "Delay" => owner == TaskName && IsDelaySignature(method),
                    "Run" => owner == TaskName && p.Count is 1 or 2 &&
                        (p.Count == 1 || IsCancellationToken(p[1].ParameterType)) &&
                        (arity == 0 && SameOwnerArg(r, TaskName) &&
                            (CapabilityType(p[0].ParameterType, "System.Action") || IsFrameworkGeneric(p[0].ParameterType, "System.Func`1", r)) ||
                         ReturnsFactoryTask() && p[0].ParameterType is GenericInstanceType { GenericArguments: [var output] } func &&
                            OpenName(func) == "System.Func`1" && ScalarPlatformType(func.ElementType) &&
                            (MethodSlot(output, 0) || IsFrameworkGeneric(output, TaskName + "`1", ((GenericInstanceType)r).GenericArguments[0]))),
                    "get_CompletedTask" => NoArgs() && SameOwnerArg(r, owner),
                    "get_Factory" => owner == TaskName && NoArgs() && r.FullName == Tasks + "TaskFactory" && TaskContractType(r),
                    "Yield" => owner == TaskName && NoArgs() && r.FullName == YieldName && TaskContractType(r),
                    "FromResult" => ReturnsFactoryTask() && p.Count == 1 && MethodSlot(p[0].ParameterType, 0),
                    "FromCanceled" => (arity == 0 && SameOwnerArg(r, owner) || ReturnsFactoryTask()) &&
                        p.Count == 1 && IsCancellationToken(p[0].ParameterType),
                    "FromException" => (arity == 0 && SameOwnerArg(r, owner) || ReturnsFactoryTask()) &&
                        p is [{ ParameterType.FullName: "System.Exception" }] && ScalarPlatformType(p[0].ParameterType),
                    "WhenAll" or "WhenAny" => owner == TaskName && IsTaskCombinatorApi(method),
                    _ => false
                };
            }
            if (!method.HasThis || arity != 0)
            {
                return false;
            }

            if (owner is TaskName or TaskName + "`1" or ValueTaskName or ValueTaskName + "`1")
            {
                bool value = owner.StartsWith(ValueTaskName, StringComparison.Ordinal);
                return method.Name switch
                {
                    ".ctor" when owner == TaskName => Ret("System.Void") &&
                        (p.Count == 1 && CapabilityType(p[0].ParameterType, "System.Action") ||
                         p.Count == 2 && CapabilityType(p[1].ParameterType, "System.Object") &&
                         IsFrameworkGeneric(p[0].ParameterType, "System.Action`1", type.Module.TypeSystem.Object)),
                    "Start" => owner == TaskName && p.Count == 0 && Ret("System.Void"),
                    ".ctor" => value && Ret("System.Void") && (p.Count == 1 &&
                        (Slot(p[0].ParameterType) || SameOwnerArg(p[0].ParameterType, TaskName)) ||
                        p.Count == 2 && SameOwnerArg(p[0].ParameterType, SourceName) && CapabilityType(p[1].ParameterType, "System.Int16")),
                    "Wait" => !value && (p.Count == 0 && Ret("System.Void") ||
                        p.Count == 1 && CapabilityType(p[0].ParameterType, "System.Int32") && Ret("System.Boolean")),
                    "get_IsCompleted" or "get_IsCompletedSuccessfully" or "get_IsFaulted" or "get_IsCanceled" => p.Count == 0 && Ret("System.Boolean"),
                    "get_Status" => !value && p.Count == 0 && r.FullName == TaskStatusName && TaskContractType(r),
                    "get_Exception" => !value && p.Count == 0 && Ret("System.AggregateException"),
                    "get_AsyncState" => !value && p.Count == 0 && Ret("System.Object"),
                    "get_CreationOptions" => !value && p.Count == 0 && r.FullName == TaskCreationOptionsName && TaskContractType(r),
                    "get_Result" => p.Count == 0 && Slot(r),
                    "GetAwaiter" => p.Count == 0 && SameOwnerArg(r, value ? ValueAwaiterName : AwaiterName),
                    "ConfigureAwait" => p is [{ ParameterType.MetadataType: MetadataType.Boolean }] && SameOwnerArg(r, value ? ConfigValueTask : ConfigTask),
                    "AsTask" => value && p.Count == 0 && SameOwnerArg(r, TaskName),
                    "Preserve" => value && p.Count == 0 && SameOwnerArg(r, ValueTaskName),
                    _ => false
                };
            }
            if (owner == YieldName)
            {
                return method.Name == "GetAwaiter" && NoArgs() && r.FullName == YieldAwaiterName && TaskContractType(r);
            }

            if (owner is ConfigTask or ConfigTask + "`1" or ConfigValueTask or ConfigValueTask + "`1")
            {
                string nested = owner + (owner.StartsWith(ConfigValueTask, StringComparison.Ordinal) ? "/ConfiguredValueTaskAwaiter" : "/ConfiguredTaskAwaiter");
                return method.Name == "GetAwaiter" && NoArgs() && OpenName(r) == nested && TaskContractType(r) &&
                    (generic == null || r is GenericInstanceType { GenericArguments.Count: 1 } result && Slot(result.GenericArguments[0]));
            }
            bool TakesContinuation() => Ret("System.Void") && p is [{ ParameterType.FullName: "System.Action" }] &&
                ScalarPlatformType(p[0].ParameterType);
            if (owner is NotifyCompletionName or CriticalNotifyCompletionName)
            {
                return method.Name == (owner == CriticalNotifyCompletionName ? "UnsafeOnCompleted" : "OnCompleted") && TakesContinuation();
            }

            if (!IsTaskAwaiterType(owner))
            {
                return false;
            }

            return method.Name switch
            {
                "get_IsCompleted" => p.Count == 0 && Ret("System.Boolean"),
                "GetResult" => p.Count == 0 && (generic == null ? Ret("System.Void") : Slot(r)),
                "OnCompleted" or "UnsafeOnCompleted" => TakesContinuation(),
                _ => false
            };
        }
    }
}
