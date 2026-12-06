using Mono.Cecil;
using SourceStatus = System.Threading.Tasks.Sources.ValueTaskSourceStatus;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string RuntimeAsyncHelper = Compiler + "AsyncHelpers";

        internal static bool IsRuntimeAsyncIntrinsic(MethodReference method)
        {
            var owner = method.DeclaringType;
            if (owner is TypeSpecification || owner.FullName != RuntimeAsyncHelper || method.HasThis || method.ExplicitThis ||
                method.Parameters is not [{ ParameterType: var parameter }])
            {
                return false;
            }

            var scope = PackageAssemblies.Scope(owner);
            if (scope.Name is not ("System.Runtime" or "System.Private.CoreLib") || !PackageAssemblies.IsFramework(scope))
            {
                return false;
            }

            var result = method.ReturnType;
            bool VoidResult() => result.MetadataType == MetadataType.Void && ScalarPlatformType(result);
            if (method is GenericInstanceMethod { GenericArguments.Count: 1 } generic &&
                generic.ElementMethod.GenericParameters.Count == 1 && method.CallingConvention == MethodCallingConvention.Generic)
            {
                return method.Name switch
                {
                    "AwaitAwaiter" or "UnsafeAwaitAwaiter" => IsMethodSlot(parameter) && VoidResult(),
                    "Await" => parameter is GenericInstanceType { GenericArguments.Count: 1 } awaitable &&
                        OpenName(awaitable) is TaskName + "`1" or ValueTaskName + "`1" or ConfigTask + "`1" or ConfigValueTask + "`1" &&
                        TaskContractType(awaitable) &&
                        IsMethodSlot(awaitable.GenericArguments[0]) && IsMethodSlot(result),
                    _ => false
                };
            }

            return method is not MethodSpecification && !method.HasGenericParameters &&
                method.CallingConvention == MethodCallingConvention.Default && method.Name == "Await" &&
                parameter is not TypeSpecification && IsRuntimeAwaitable(parameter.FullName) && TaskContractType(parameter) && VoidResult();
        }

        private static bool IsMethodSlot(TypeReference type) => type is GenericParameter { Type: GenericParameterType.Method, Position: 0 };

        private static bool IsRuntimeAwaitable(string name) => name is TaskName or ValueTaskName or ConfigTask or ConfigValueTask;

        internal static bool IsRuntimeAsyncReturn(TypeReference type, out TypeReference? resultType)
        {
            resultType = null;
            if (type is GenericInstanceType { GenericArguments.Count: 1 } task &&
                OpenName(task) is TaskName + "`1" or ValueTaskName + "`1" && TaskContractType(task))
            {
                resultType = task.GenericArguments[0];
                return true;
            }

            return type is not TypeSpecification && type.FullName is TaskName or ValueTaskName && TaskContractType(type);
        }

        internal static RuntimeAsyncPromise CreateRuntimeAsyncPromise(ManagedVm vm, TypeReference type)
        {
            if (!IsRuntimeAsyncReturn(type, out _))
            {
                throw new VmFaultException($"Unsupported runtime async return type '{type.FullName}'.");
            }

            return new RuntimeAsyncPromise(vm, type);
        }

        internal sealed class RuntimeAsyncPromise(ManagedVm vm, TypeReference type)
        {
            private readonly bool valueTask = OpenName(type) is ValueTaskName or ValueTaskName + "`1";
            private GuestTask? task;
            private object? value;
            private RuntimeAwaitRegistration? registration;

            private GuestTask Task => task ??= new GuestTask(valueTask ? TaskType(type) : type);

            internal object Value => value ??= valueTask ? new GuestAwaitable(type, Task, null) : Task;

            internal void Suspend() => _ = Task;

            internal object RegisterAwaiter(TypeReference action, Action resume)
            {
                registration ??= new RuntimeAwaitRegistration(Task, action);
                registration.Set(vm.CaptureContinuationScope(resume));
                return registration.Callback;
            }

            internal void ClearRegistration() => registration?.Clear();

            internal void SetResult(object? result)
            {
                ClearRegistration();
                if (task == null)
                {
                    // A synchronous ValueTask can store its result directly.
                    value = valueTask ? new GuestAwaitable(type, null, CopyTaskResult(vm, type, result)) :
                        SuccessfulGuestTask(vm, type, result);
                    return;
                }

                task.Finish(vm, CopyTaskResult(vm, task.Type, result), null);
            }

            internal void SetException(object exception)
            {
                ClearRegistration();
                Task.SetAsyncException(vm, exception);
            }
        }

        internal sealed class RuntimeAwait(bool returnsValue, Func<object?>? readResult, Action<RuntimeAsyncPromise, Action>? register)
        {
            private Action<RuntimeAsyncPromise, Action>? registration = register;

            internal bool Ready { get; } = register == null;
            internal bool ReturnsValue => returnsValue;
            internal object? ReadResult() => readResult?.Invoke();

            internal void Register(RuntimeAsyncPromise promise, Action resume)
            {
                var start = registration ?? throw new VmFaultException("The runtime async await has no pending registration.");
                registration = null;
                promise.Suspend();
                start(promise, resume);
            }
        }

        // The task reuses its Action across custom awaiters. Clear each registration before it resumes.
        private sealed class RuntimeAwaitRegistration
        {
            private Action? resume;

            internal RuntimeAwaitRegistration(object? task, TypeReference action)
            {
                Callback = new BclDelegate(action, new Invocation(task, null, AwaitRegistration: this));
            }

            internal BclDelegate Callback { get; }

            internal void Set(Action next) => resume = next;

            internal void Resume()
            {
                var next = resume;
                resume = null;
                next?.Invoke();
            }

            internal void Clear() => resume = null;
        }

        internal static RuntimeAwait PrepareRuntimeAwait(ManagedVm vm, MethodReference site, object? argument)
        {
            if (site.Name != "Await")
            {
                // Roslyn emits its IsCompleted test and GetResult call in the surrounding method.
                return PrepareAwaiterRegistration(vm, (GenericInstanceMethod)site, argument);
            }

            var parameter = site.Parameters[0].ParameterType;
            if (argument == null)
            {
                throw new NullReferenceException();
            }
            if (!vm.IsInstance(argument, parameter, GenericContext.Empty))
            {
                throw new InvalidCastException(parameter.FullName);
            }

            GuestTask? task;
            object? value = null;
            if (argument is GuestTask direct)
            {
                task = direct;
            }
            else if (argument is GuestAwaitable awaitable)
            {
                if (awaitable.Source is { } source)
                {
                    // Runtime Async registers directly with the source. The VM uses the default
                    // execution context and scheduler, so there is no context to capture.
                    return new RuntimeAwait(site.ReturnType.MetadataType != MetadataType.Void, () => source.Result(vm),
                        source.Status(vm) == SourceStatus.Pending ? (_, resume) => source.Register(vm, resume, null, 0) : null);
                }
                task = awaitable.Task;
                value = awaitable.Result;
                if (task == null && OpenName(parameter) is ConfigTask or ConfigTask + "`1")
                {
                    throw new NullReferenceException();
                }
            }
            else
            {
                throw new VmFaultException($"Unsupported runtime async operand '{parameter.FullName}'.");
            }

            bool returnsValue = site.ReturnType.MetadataType != MetadataType.Void;
            return new RuntimeAwait(returnsValue,
                () => task == null ? CopyTaskResult(vm, parameter, value) : task.ReadCompleted(vm, aggregate: false, returnsValue),
                task is { Completed: false } ? (_, resume) => task.OnCompleted(vm, resume) : null);
        }

        private static RuntimeAwait PrepareAwaiterRegistration(ManagedVm vm, GenericInstanceMethod site, object? argument)
        {
            bool unsafeAwait = site.Name == "UnsafeAwaitAwaiter";
            var contract = CompilerContract(site.Module, unsafeAwait ? "ICriticalNotifyCompletion" : "INotifyCompletion");
            var awaiterType = site.GenericArguments[0];
            if (!vm.IsGuestAssignable(awaiterType, contract) || !vm.IsInstance(argument, contract, GenericContext.Empty) ||
                !vm.IsInstance(argument, awaiterType, GenericContext.Empty))
            {
                throw new VmFaultException($"The awaiter must implement '{contract.FullName}'.");
            }

            if (argument is GuestAwaitable builtIn)
            {
                return new RuntimeAwait(false, null, (_, resume) => Schedule(vm, builtIn, resume, !unsafeAwait));
            }

            var action = new TypeReference("System", "Action", site.Module, site.Module.TypeSystem.CoreLibrary);
            var method = new MethodReference(unsafeAwait ? "UnsafeOnCompleted" : "OnCompleted", site.Module.TypeSystem.Void,
                contract) { HasThis = true };
            method.Parameters.Add(new ParameterDefinition(action));

            // Registration uses the by-value awaiter argument while GetResult uses the caller's local.
            var awaiter = awaiterType.IsValueType || vm.FindGuestType(awaiterType)?.IsValueType == true ? vm.Copy(argument) : argument;
            return new RuntimeAwait(false, null, (promise, resume) =>
            {
                var callback = promise.RegisterAwaiter(action, resume);
                try
                {
                    using var boundary = new IlMachine.ExceptionBoundary();
                    vm.Call(method, GenericContext.Empty, awaiter, [callback], virtualCall: true, constrained: awaiterType);
                }
                catch (Exception error)
                {
                    promise.ClearRegistration();
                    if (IlMachine.Catchable(error))
                    {
                        throw new VmFaultException($"Guest awaiter '{awaiterType.FullName}' failed to register its continuation.", error);
                    }

                    throw;
                }
            });
        }
    }
}
