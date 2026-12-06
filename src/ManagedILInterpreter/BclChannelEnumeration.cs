using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string AsyncCollectionNamespace = "System.Collections.Generic";
        internal const string AsyncEnumerableName = AsyncCollectionNamespace + ".IAsyncEnumerable`1";
        internal const string AsyncEnumeratorName = AsyncCollectionNamespace + ".IAsyncEnumerator`1";
        private const string ConfiguredAsyncEnumerableName = Compiler + "ConfiguredCancelableAsyncEnumerable`1";
        private const string ConfiguredAsyncEnumeratorName = ConfiguredAsyncEnumerableName + "/Enumerator";
        private const string AsyncEnumerableExtensionsName = Tasks + "TaskAsyncEnumerableExtensions";
        internal const string AsyncDisposableName = "System.IAsyncDisposable";

        private sealed record ConfiguredAsyncEnumerable(TypeReference Type, object? Source, object Token, bool CaptureContext)
            : IFrameworkValue;

        private sealed record ConfiguredAsyncEnumerator(TypeReference Type, object? Enumerator, bool CaptureContext)
            : IFrameworkValue;

        private sealed class GuestChannelEnumeration(TypeReference type, GuestChannelReader reader, object declaredToken) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            public TypeReference EnumeratorType { get; } = MakeContract(reader.Element, AsyncCollectionNamespace, "IAsyncEnumerator`1");

            private object token = CancellationToken.None;
            private GuestCancellationSource? linkedSource;
            private object? current;
            private bool active;
            private bool draining;
            private bool moving;
            private short version;

            public GuestChannelEnumeration GetEnumerator(ManagedVm vm, object enumeratorToken)
            {
                var enumerator = active ? new GuestChannelEnumeration(Type, reader, declaredToken) : this;
                enumerator.token = enumerator.SelectToken(vm, enumeratorToken);
                enumerator.active = true;
                return enumerator;
            }

            private object SelectToken(ManagedVm vm, object enumeratorToken)
            {
                if (!CancellationCanBeCanceled(declaredToken))
                {
                    return enumeratorToken;
                }
                if (!CancellationCanBeCanceled(enumeratorToken) || Equals(declaredToken, enumeratorToken))
                {
                    return declaredToken;
                }

                var module = Type.Module;
                var source = new GuestCancellationSource(new TypeReference("System.Threading", "CancellationTokenSource",
                    module, module.TypeSystem.CoreLibrary));
                try
                {
                    source.AddLink(RegisterLinkedCancellation(vm, declaredToken, source));
                    source.AddLink(RegisterLinkedCancellation(vm, enumeratorToken, source));
                }
                catch
                {
                    source.Dispose();
                    throw;
                }

                linkedSource = source;
                return source.Token;
            }

            public object? Current(ManagedVm vm) => CopyElement(vm, reader.Element,
                current ?? vm.Default(reader.Element, GenericContext.Empty));

            public GuestAwaitable MoveNext(ManagedVm vm, TypeReference valueTaskType)
            {
                if (!active)
                {
                    return new GuestAwaitable(valueTaskType, null, false);
                }
                if (moving)
                {
                    throw new NotSupportedException();
                }

                moving = true;
                short moveVersion = unchecked(++version);
                var result = Advance(vm, valueTaskType, null, null);
                return result.Task is { } task
                    ? new GuestAwaitable(valueTaskType, null, null, new ChannelValueTaskSource(task, () => version == moveVersion))
                    : result;
            }

            private GuestAwaitable Advance(ManagedVm vm, TypeReference valueTaskType, GuestTask? promise, GuestAwaitable? wait)
            {
                bool hasItem = false;
                try
                {
                    while (true)
                    {
                        vm.Tick();
                        if (wait != null)
                        {
                            if (wait.Task is { Completed: false } pending)
                            {
                                var completion = promise ?? new GuestTask(TaskType(valueTaskType), inlineAwaiters: true);
                                pending.OnCompleted(vm, () => Advance(vm, valueTaskType, completion, wait));
                                return new GuestAwaitable(valueTaskType, completion, null);
                            }

                            var ready = wait.Task == null ? wait.Result : wait.Task.ReadCompleted(vm, false);
                            if (ready is not true)
                            {
                                break;
                            }
                            draining = true;
                        }

                        if (draining && reader.TryRead(vm, out var item))
                        {
                            current = item;
                            hasItem = true;
                            break;
                        }

                        // After readiness succeeds, read the available batch before checking cancellation again.
                        draining = false;
                        wait = reader.WaitToRead(vm, valueTaskType, token);
                    }
                }
                catch (Exception error) when (IlMachine.Catchable(error))
                {
                    Close();
                    var cause = error is RestoredGuestException restored ? restored.Cause : error;
                    var fault = promise ?? new GuestTask(TaskType(valueTaskType));
                    fault.SetAsyncException(vm, cause is GuestException guest ? guest.Value : cause);
                    return new GuestAwaitable(valueTaskType, fault, null);
                }

                moving = false;
                if (!hasItem)
                {
                    Close();
                }

                promise?.Finish(vm, hasItem, null);
                return new GuestAwaitable(valueTaskType, promise, hasItem);
            }

            public void Dispose()
            {
                if (moving)
                {
                    throw new NotSupportedException();
                }
                if (active)
                {
                    unchecked { version++; }
                }

                Close();
            }

            private void Close()
            {
                active = draining = moving = false;
                current = null;
                token = CancellationToken.None;
                linkedSource?.Dispose();
                linkedSource = null;
            }
        }

        internal static object? DefaultChannelEnumerationValue(TypeReference type) => OpenName(type) switch
        {
            ConfiguredAsyncEnumerableName when IsAsyncEnumerationType(type, ConfiguredAsyncEnumerableName) =>
                new ConfiguredAsyncEnumerable(type, null, CancellationToken.None, false),
            ConfiguredAsyncEnumeratorName when IsAsyncEnumerationType(type, ConfiguredAsyncEnumeratorName) =>
                new ConfiguredAsyncEnumerator(type, null, false),
            _ => null
        };

        private static bool IsAsyncEnumerationType(TypeReference type, string name) =>
            type is GenericInstanceType { GenericArguments.Count: 1 } && OpenName(type) == name && TaskContractType(type);

        internal static bool IsChannelEnumerationApi(MethodReference method)
        {
            if (method.Name is not ("ReadAllAsync" or "ConfigureAwait" or "WithCancellation" or "GetAsyncEnumerator" or
                "MoveNextAsync" or "get_Current" or "DisposeAsync"))
            {
                return false;
            }

            var owner = method.DeclaringType;
            var parameters = method.Parameters;
            var returns = method.ReturnType;
            if (method is GenericInstanceMethod { GenericArguments.Count: 1, ElementMethod.GenericParameters.Count: 1 } extension &&
                !method.HasThis && !method.ExplicitThis && method.CallingConvention == MethodCallingConvention.Generic &&
                CapabilityType(owner, AsyncEnumerableExtensionsName, "System.Threading.Tasks.Extensions"))
            {
                return parameters is [{ ParameterType: var source }, { ParameterType: var option }] &&
                    IsAsyncEnumerationType(source, AsyncEnumerableName) && IsAsyncEnumerationType(returns, ConfiguredAsyncEnumerableName) &&
                    IsSlot(((GenericInstanceType)source).GenericArguments[0], extension.GenericArguments[0], GenericParameterType.Method) &&
                    IsSlot(((GenericInstanceType)returns).GenericArguments[0], extension.GenericArguments[0], GenericParameterType.Method) &&
                    (method.Name == "ConfigureAwait" && CapabilityType(option, "System.Boolean") ||
                        method.Name == "WithCancellation" && IsCancellationToken(option));
            }

            if (!method.HasThis || !CancellationSignature(method))
            {
                return false;
            }

            if (CapabilityType(owner, AsyncDisposableName))
            {
                return method.Name == "DisposeAsync" && parameters.Count == 0 && IsCancellationValueTask(returns);
            }
            if (owner is not GenericInstanceType { GenericArguments.Count: 1 } generic)
            {
                return false;
            }

            var element = generic.GenericArguments[0];
            bool Returns(string name) => IsAsyncEnumerationType(returns, name) &&
                IsSlot(((GenericInstanceType)returns).GenericArguments[0], element, GenericParameterType.Type);
            bool TakesToken() => parameters is [{ ParameterType: var token }] && IsCancellationToken(token);
            bool ReturnsBooleanAwaitable(string name) => TaskContractType(returns) &&
                IsFrameworkGeneric(returns, name, method.Module.TypeSystem.Boolean);

            if (ChannelGeneric(owner, ChannelReaderName, 1))
            {
                return method.Name == "ReadAllAsync" && TakesToken() && Returns(AsyncEnumerableName);
            }
            if (!TaskContractType(owner))
            {
                return false;
            }

            return (OpenName(owner), method.Name) switch
            {
                (AsyncEnumerableName, "GetAsyncEnumerator") => TakesToken() && Returns(AsyncEnumeratorName),
                (AsyncEnumeratorName or ConfiguredAsyncEnumeratorName, "get_Current") =>
                    parameters.Count == 0 && IsSlot(returns, element, GenericParameterType.Type),
                (AsyncEnumeratorName, "MoveNextAsync") => parameters.Count == 0 && ReturnsBooleanAwaitable(ValueTaskName + "`1"),
                (ConfiguredAsyncEnumerableName, "ConfigureAwait") => Returns(ConfiguredAsyncEnumerableName) &&
                    parameters is [{ ParameterType: var option }] && CapabilityType(option, "System.Boolean"),
                (ConfiguredAsyncEnumerableName, "WithCancellation") => TakesToken() && Returns(ConfiguredAsyncEnumerableName),
                (ConfiguredAsyncEnumerableName, "GetAsyncEnumerator") => parameters.Count == 0 && Returns(ConfiguredAsyncEnumeratorName),
                (ConfiguredAsyncEnumeratorName, "MoveNextAsync") => parameters.Count == 0 && ReturnsBooleanAwaitable(ConfigValueTask + "`1"),
                (ConfiguredAsyncEnumeratorName, "DisposeAsync") => parameters.Count == 0 &&
                    CapabilityType(returns, ConfigValueTask, "System.Threading.Tasks.Extensions"),
                _ => false
            };

            static bool IsSlot(TypeReference slot, TypeReference argument, GenericParameterType kind) =>
                slot is GenericParameter { Position: 0 } parameter && parameter.Type == kind || Matches(slot, argument);
        }

        private static bool TryChannelEnumeration(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!IsChannelEnumerationApi(method))
            {
                return false;
            }

            string name = method.Name;
            var returns = method.ReturnType;
            if (!method.HasThis)
            {
                result = name == "WithCancellation" ? new ConfiguredAsyncEnumerable(returns, args[0], args[1]!, true) :
                    new ConfiguredAsyncEnumerable(returns, args[0], CancellationToken.None, (bool)args[1]!);
                return true;
            }

            string owner = OpenName(method.DeclaringType);
            switch (target)
            {
                case GuestChannelReader reader when name == "ReadAllAsync" && Matches(reader.Type, method.DeclaringType):
                    result = new GuestChannelEnumeration(returns, reader, args[0]!);
                    return true;
                case GuestChannelEnumeration enumeration when owner is AsyncEnumerableName or AsyncEnumeratorName or AsyncDisposableName:
                    switch (name)
                    {
                        case "GetAsyncEnumerator": result = enumeration.GetEnumerator(vm, args[0]!); return true;
                        case "get_Current": result = enumeration.Current(vm); return true;
                        case "MoveNextAsync": result = enumeration.MoveNext(vm, returns); return true;
                        case "DisposeAsync":
                            enumeration.Dispose();
                            result = new GuestAwaitable(returns, null, null);
                            return true;
                    }
                    break;
                case ConfiguredAsyncEnumerable enumerable when owner == ConfiguredAsyncEnumerableName:
                    switch (name)
                    {
                        case "WithCancellation": result = enumerable with { Token = args[0]! }; return true;
                        case "ConfigureAwait": result = enumerable with { CaptureContext = (bool)args[0]! }; return true;
                        case "GetAsyncEnumerator":
                            var element = ((GenericInstanceType)enumerable.Type).GenericArguments[0];
                            var source = MakeContract(element, AsyncCollectionNamespace, "IAsyncEnumerable`1");
                            var iterator = MakeContract(element, AsyncCollectionNamespace, "IAsyncEnumerator`1");
                            var token = new TypeReference("System.Threading", "CancellationToken", method.Module, method.Module.TypeSystem.CoreLibrary, true);
                            var get = KeyMethod(source, "GetAsyncEnumerator", iterator, token);
                            result = new ConfiguredAsyncEnumerator(returns, vm.Call(get, GenericContext.Empty,
                                enumerable.Source, [enumerable.Token], virtualCall: true), enumerable.CaptureContext);
                            return true;
                    }
                    break;
                case ConfiguredAsyncEnumerator iterator when owner == ConfiguredAsyncEnumeratorName:
                    result = InvokeConfiguredAsyncEnumerator(vm, method, iterator);
                    return true;
            }

            return false;
        }

        private static object? InvokeConfiguredAsyncEnumerator(ManagedVm vm, MethodReference method, ConfiguredAsyncEnumerator iterator)
        {
            var element = ((GenericInstanceType)iterator.Type).GenericArguments[0];
            var module = method.Module;
            var system = module.TypeSystem;
            TypeReference contract = MakeContract(element, AsyncCollectionNamespace, "IAsyncEnumerator`1");
            if (method.Name == "get_Current")
            {
                return vm.Call(KeyMethod(contract, "get_Current", element), GenericContext.Empty, iterator.Enumerator, [], virtualCall: true);
            }

            bool move = method.Name == "MoveNextAsync";
            TypeReference awaitable;
            if (move)
            {
                var genericAwaitable = new GenericInstanceType(new TypeReference("System.Threading.Tasks", "ValueTask`1", module, system.CoreLibrary, true));
                genericAwaitable.GenericArguments.Add(system.Boolean);
                awaitable = genericAwaitable;
            }
            else
            {
                contract = new TypeReference("System", "IAsyncDisposable", module, system.CoreLibrary);
                awaitable = new TypeReference("System.Threading.Tasks", "ValueTask", module, system.CoreLibrary, true);
            }

            var value = vm.Call(KeyMethod(contract, method.Name, awaitable), GenericContext.Empty, iterator.Enumerator, [], virtualCall: true);
            return vm.Call(KeyMethod(awaitable, "ConfigureAwait", method.ReturnType, system.Boolean), GenericContext.Empty,
                value, [iterator.CaptureContext]);
        }
    }
}
