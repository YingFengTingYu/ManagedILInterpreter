using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsTaskCombinatorApi(MethodReference method)
        {
            var typeArgs = (method as GenericInstanceMethod)?.GenericArguments;
            if (typeArgs is { Count: not 1 } ||
                (method is GenericInstanceMethod generic ? generic.ElementMethod : method).GenericParameters.Count != (typeArgs?.Count ?? 0))
            {
                return false;
            }

            bool all = method.Name == "WhenAll";
            bool ResultSlot(TypeReference type) => typeArgs != null && (type is GenericParameter parameter
                ? parameter.Type == GenericParameterType.Method && parameter.Position == 0
                : Matches(type, typeArgs[0]));
            bool InputTask(TypeReference type) => TaskContractType(type) && (typeArgs == null
                ? type is not TypeSpecification && type.FullName == TaskName
                : type is GenericInstanceType { GenericArguments.Count: 1 } task && OpenName(task) == TaskName + "`1" &&
                    ResultSlot(task.GenericArguments[0]));

            bool Output(TypeReference type) => all && typeArgs == null ? InputTask(type) :
                type is GenericInstanceType { GenericArguments.Count: 1 } promise && OpenName(type) == TaskName + "`1" &&
                TaskContractType(type) && (all
                    ? promise.GenericArguments[0] is ArrayType { IsVector: true } vector && ResultSlot(vector.ElementType)
                    : InputTask(promise.GenericArguments[0]));

            return Output(method.ReturnType) && method.Parameters switch
            {
                [{ ParameterType: ArrayType { IsVector: true } array }] => InputTask(array.ElementType),
                [{ ParameterType: GenericInstanceType { GenericArguments.Count: 1 } sequence }] =>
                    OpenName(sequence) is EnumerableName or ReadOnlySpanName && ScalarPlatformType(sequence) &&
                    InputTask(sequence.GenericArguments[0]),
                [{ ParameterType: var left }, { ParameterType: var right }] => !all && InputTask(left) && InputTask(right),
                _ => false
            };
        }

        private static GuestTask CombineTasks(ManagedVm vm, MethodReference method, object?[] args)
        {
            bool all = method.Name == "WhenAll";
            var inputs = TaskInputs(vm, method, args, all);
            var output = method.ReturnType;
            if (!all)
            {
                return FirstTask(vm, output, inputs);
            }

            if (output is GenericInstanceType result)
            {
                return AllTasks(vm, output, inputs, ((ArrayType)result.GenericArguments[0]).ElementType);
            }

            return inputs.Count switch
            {
                0 => CompletedGuestTask(vm, output),
                1 => inputs[0],
                _ => AllTasks(vm, output, inputs, null)
            };
        }

        private static List<GuestTask> TaskInputs(ManagedVm vm, MethodReference method, object?[] args, bool all)
        {
            if (args.Length == 2)
            {
                return [RequiredTask(args[0], "task1"), RequiredTask(args[1], "task2")];
            }

            var source = args[0] ?? throw new ArgumentNullException("tasks");
            var contract = method.Parameters[0].ParameterType;
            var element = contract is ArrayType arrayContract ? arrayContract.ElementType :
                ((GenericInstanceType)contract).GenericArguments[0];
            bool direct = source is Array or BclSpan ||
                source is BclList list && Matches(((GenericInstanceType)list.Type).GenericArguments[0], element);
            bool untypedJoin = all && method.ReturnType is not GenericInstanceType;
            if (!all && direct)
            {
                (int Length, Func<int, object?> Item) directItems = source switch
                {
                    Array array => (array.Length, array.GetValue),
                    BclSpan span => (span.Length, index => span.Address(vm, index).Value),
                    BclList taskList => (taskList.Items.Count, index => taskList.Items[index]),
                    _ => throw new VmFaultException("Expected a task list.")
                };
                if (directItems.Length == 2)
                {
                    return [RequiredTask(directItems.Item(0), "task1"), RequiredTask(directItems.Item(1), "task2")];
                }
            }
            if (!direct && source is GuestObject guest && OpenName(contract) == EnumerableName)
            {
                source = TaskCollectionSource(vm, guest, element, all, untypedJoin);
            }

            var tasks = new List<GuestTask>();
            bool deferNullCheck = untypedJoin || direct;
            var items = source is BclSpan descriptor ? SpanTasks(descriptor) : LinqSource(vm, contract, element, source);
            foreach (object? item in items)
            {
                vm.Tick();
                CheckLength(tasks.Count + 1);
                tasks.Add(deferNullCheck && item == null ? null! : RequiredTask(item));
            }

            if (deferNullCheck)
            {
                foreach (var task in tasks)
                {
                    vm.Tick();
                    RequiredTask(task);
                }
            }

            return tasks;

            IEnumerable<object?> SpanTasks(BclSpan span)
            {
                for (int i = 0; i < span.Length; i++)
                {
                    yield return span.Address(vm, i).Value;
                }
            }
        }

        private static object TaskCollectionSource(ManagedVm vm, GuestObject source, TypeReference element, bool all, bool untypedJoin)
        {
            var contract = MakeContract(element, "System.Collections.Generic", "ICollection`1");
            if (!vm.IsInstance(source, contract, GenericContext.Empty))
            {
                return source;
            }

            int count = CollectionCount(vm, source, contract);
            if (untypedJoin)
            {
                return source;
            }

            if (!all && count < 0)
            {
                count = 0;
            }

            return CopyGuestCollection(vm, source, contract, element, count);
        }

        private static GuestTask RequiredTask(object? item, string? parameter = null) => item switch
        {
            GuestTask task => task,
            null when parameter != null => throw new ArgumentNullException(parameter),
            null => throw new ArgumentException("The tasks argument included a null value.", "tasks"),
            _ => throw new InvalidCastException("Expected a task from the mod session.")
        };

        private static GuestTask FirstTask(ManagedVm vm, TypeReference output, List<GuestTask> inputs)
        {
            if (inputs.Count == 0)
            {
                throw new ArgumentException("The tasks argument contains no tasks.", "tasks");
            }

            var promise = new GuestTask(output);
            foreach (var input in inputs)
            {
                vm.Tick();
                if (input.Completed)
                {
                    promise.Finish(vm, input, null);
                    return promise;
                }
            }

            var subscriptions = new List<LinkedListNode<Action<GuestTask>>>(inputs.Count);
            var distinct = new HashSet<GuestTask>();
            Action<GuestTask> observe = Win;
            try
            {
                foreach (var input in inputs)
                {
                    vm.Tick();
                    if (distinct.Add(input))
                    {
                        subscriptions.Add(input.ObserveCompletion(observe));
                    }
                }
            }
            catch
            {
                RemoveSubscriptions(subscriptions);
                throw;
            }
            return promise;

            void Win(GuestTask winner)
            {
                RemoveSubscriptions(subscriptions);
                promise.Finish(vm, winner, null);
            }
        }

        private static void RemoveSubscriptions(List<LinkedListNode<Action<GuestTask>>> subscriptions)
        {
            foreach (var subscription in subscriptions)
            {
                subscription.List?.Remove(subscription);
            }
            subscriptions.Clear();
        }

        private static GuestTask AllTasks(ManagedVm vm, TypeReference output, List<GuestTask> inputs, TypeReference? resultElement)
        {
            var promise = new GuestTask(output);
            int pending = inputs.Count;
            var failed = resultElement == null ? new List<GuestTask>() : null;
            List<LinkedListNode<Action<GuestTask>>>? registered = null;
            if (pending == 0)
            {
                Finish();
            }
            else
            {
                Action<GuestTask> observe = Observe;
                try
                {
                    foreach (var input in inputs)
                    {
                        vm.Tick();
                        if (input.Completed)
                        {
                            Observe(input);
                        }
                        else
                        {
                            (registered ??= []).Add(input.ObserveCompletion(observe));
                        }
                    }
                }
                catch
                {
                    if (registered != null)
                    {
                        RemoveSubscriptions(registered);
                    }
                    throw;
                }
            }
            return promise;

            void Observe(GuestTask input)
            {
                if (!input.Succeeded)
                {
                    failed?.Add(input);
                }

                if (--pending == 0)
                {
                    Finish();
                }
            }

            void Finish()
            {
                // Typed joins inspect their inputs in argument order. Untyped joins record failures as they arrive.
                List<GuestTaskError>? faults = null;
                GuestTask? canceled = null;
                foreach (var input in failed ?? inputs)
                {
                    vm.Tick();
                    if (input.Faults.Length != 0)
                    {
                        faults ??= [];
                        if (faults.Count + input.Faults.Length > MaxCollectionLength)
                        {
                            throw new VmLimitException("Too many exceptions in the mod task combination.");
                        }
                        foreach (var fault in input.Faults)
                        {
                            vm.Tick();
                            faults.Add(fault);
                        }
                    }
                    else if (input.Canceled)
                    {
                        canceled ??= input;
                    }
                }

                if (faults != null)
                {
                    promise.FinishFaults(vm, faults.ToArray());
                }
                else if (canceled != null)
                {
                    promise.CopyCompletionFrom(vm, canceled);
                }
                else
                {
                    Array? results = null;
                    if (resultElement != null)
                    {
                        results = vm.NewArray(resultElement, GenericContext.Empty, inputs.Count);
                        for (int i = 0; i < inputs.Count; i++)
                        {
                            vm.Tick();
                            results.SetValue(CopyElement(vm, resultElement, inputs[i].Result), i);
                        }
                    }

                    promise.Finish(vm, results, null);
                }
            }
        }
    }
}
