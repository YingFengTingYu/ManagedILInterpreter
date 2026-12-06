using System.Runtime.CompilerServices;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal readonly ConditionalWeakTable<AggregateException, ManagedBcl.AggregateState> Aggregates = new();
        internal readonly ConditionalWeakTable<AggregateException, object> AggregateViews = new();
    }

    internal static partial class ManagedBcl
    {
        internal sealed record AggregateState(string Title, int ExpandedSize, int Depth);

        private static object GuestError(Exception error) => error is GuestException guest ? guest.Value : error;
        private static AggregateException? AggregatePayload(object? value) =>
            (value is GuestObject obj ? obj.FrameworkBase : value) as AggregateException;

        // An aggregate may contain another aggregate multiple times. Bound the expanded
        // message before handing the real exception to CLR code that may format it.
        private static AggregateException AggregateErrors(ManagedVm vm, string? message, Exception[] inner)
        {
            var error = new AggregateException(message, inner);
            string title = message ?? new AggregateException().Message;
            long size = title.Length + 1L;
            int depth = 1;
            foreach (var child in inner)
            {
                vm.Tick();
                var nested = AggregatePayload(GuestError(child));
                if (nested != null && vm.Aggregates.TryGetValue(nested, out var state))
                {
                    size += state.ExpandedSize;
                    depth = Math.Max(depth, state.Depth + 1);
                }
                else
                {
                    size += child.Message.Length;
                }

                size += 3;
            }
            const int maximumExceptionNesting = 96;
            if (size > MaxCollectionLength || depth > maximumExceptionNesting)
            {
                throw new VmLimitException("Aggregate exception exceeds the mod size or nesting limit.");
            }

            vm.Aggregates.Add(error, new(title, (int)size, depth));
            return error;
        }

        private static bool TryAggregate(ManagedVm vm, MethodReference site, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site.CallingConvention != MethodCallingConvention.Default ||
                site.HasGenericParameters || site is MethodSpecification)
            {
                return false;
            }

            const string aggregateType = "System.AggregateException";
            const string exceptionType = "System.Exception";
            string owner = site.DeclaringType.FullName;
            if (owner == aggregateType && site.Name == ".ctor" && site.ReturnType.MetadataType == MetadataType.Void)
            {
                string? title = null;
                int offset = 0;
                if (site.Parameters.Count > 0 && site.Parameters[0].ParameterType.MetadataType == MetadataType.String)
                {
                    title = (string?)args[0];
                    offset++;
                }
                Exception[] inner;
                if (site.Parameters.Count == offset)
                {
                    inner = [];
                }
                else if (site.Parameters.Count == offset + 1)
                {
                    var input = site.Parameters[offset].ParameterType;
                    if (input.FullName == exceptionType && offset == 1 && ScalarPlatformType(input))
                    {
                        inner = [AsException(args[offset]) ?? throw new ArgumentNullException("innerException")];
                    }
                    else if (input is ArrayType { IsVector: true } array && IsExceptionType(array.ElementType) ||
                                            input is GenericInstanceType sequence && OpenName(sequence) == EnumerableName &&
                                            sequence.GenericArguments.Count == 1 && IsExceptionType(sequence.GenericArguments[0]) &&
                                            PackageAssemblies.IsFramework(PackageAssemblies.Scope(sequence)))
                    {
                        object source = args[offset] ?? throw new ArgumentNullException("innerExceptions");
                        var element = input is ArrayType a ? a.ElementType : ((GenericInstanceType)input).GenericArguments[0];
                        if (source is GuestObject guest)
                        {
                            var collection = MakeContract(element, "System.Collections.Generic", "ICollection`1");
                            if (vm.IsInstance(guest, collection, GenericContext.Empty))
                            {
                                source = CopyGuestCollection(vm, guest, collection, element, CollectionCount(vm, guest, collection));
                            }
                        }
                        var collected = new List<Exception>();
                        foreach (object? item in LinqSource(vm, input, element, source))
                        {
                            vm.Tick();
                            if (collected.Count >= MaxCollectionLength)
                            {
                                throw new VmLimitException("Too many exceptions in the mod aggregate.");
                            }
                            // The CLR materializes the enumerable before checking for null elements.
                            collected.Add(AsException(item)!);
                        }
                        inner = collected.ToArray();
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }

                var error = AggregateErrors(vm, title, inner);
                if (construct)
                {
                    result = error;
                }
                else if (target is GuestObject derived)
                {
                    derived.FrameworkBase = error;
                    derived.ExceptionState = new(title, error.InnerException is { } first ? GuestError(first) : null);
                    derived.ExceptionHResult = error.HResult;
                }
                else
                {
                    return false;
                }

                return true;
            }

            var aggregate = AggregatePayload(target);
            if (site.Name == "GetBaseException" && args.Length == 0 && IsExceptionType(site.ReturnType) && target != null)
            {
                object current = target;
                if (aggregate != null)
                {
                    while (AggregatePayload(current) is { InnerExceptions.Count: 1 } next)
                    {
                        vm.Tick();
                        current = GuestError(next.InnerExceptions[0]);
                    }
                }
                else
                {
                    while ((current is GuestObject g ? g.ExceptionState?.Inner :
                        current is Exception { InnerException: { } cause } ? GuestError(cause) : null) is { } next)
                    {
                        vm.Tick();
                        current = next;
                    }
                }
                result = current;
                return true;
            }
            if (aggregate == null)
            {
                return false;
            }

            vm.Aggregates.TryGetValue(aggregate, out var tracked);
            switch (site.Name)
            {
                case "get_InnerExceptions" when owner == aggregateType && args.Length == 0 &&
                    site.ReturnType.FullName == "System.Collections.ObjectModel.ReadOnlyCollection`1<System.Exception>":
                    result = vm.AggregateViews.GetValue(aggregate, e =>
                        ReadOnlySnapshot(vm, site.ReturnType, e.InnerExceptions.Select(GuestError).ToArray()));
                    return true;
                case "get_Message" when args.Length == 0 && site.ReturnType.MetadataType == MetadataType.String:
                    result = AggregateMessage(vm, site.Module, aggregate, tracked);
                    return true;
                case "Flatten" when owner == aggregateType && args.Length == 0 && site.ReturnType.FullName == aggregateType:
                    if (tracked?.Title == null) { result = aggregate.Flatten(); return true; }
                    var pending = new Queue<AggregateException>();
                    var leaves = new List<Exception>();
                    pending.Enqueue(aggregate);
                    while (pending.TryDequeue(out var group))
                    {
                        foreach (var item in group.InnerExceptions)
                        {
                            vm.Tick();
                            if (AggregatePayload(GuestError(item)) is { } nested)
                            {
                                pending.Enqueue(nested);
                            }
                            else
                            {
                                leaves.Add(item);
                            }
                        }
                    }
                    string title = target is GuestObject ? ErrorMessage(vm, site.Module, target) : tracked.Title;
                    result = AggregateErrors(vm, title, leaves.ToArray());
                    return true;
                case "Handle" when owner == aggregateType && site.FullName == "System.Void System.AggregateException::Handle(System.Func`2<System.Exception,System.Boolean>)":
                    var predicate = args[0] as BclDelegate ?? throw new ArgumentNullException("predicate");
                    var remaining = new List<Exception>();
                    foreach (var item in aggregate.InnerExceptions)
                    {
                        if (!(bool)InvokeDelegate(vm, predicate, [GuestError(item)])!)
                        {
                            remaining.Add(item);
                        }
                    }
                    if (remaining.Count != 0)
                    {
                        throw AggregateErrors(vm, ErrorMessage(vm, site.Module, target!), remaining.ToArray());
                    }

                    return true;
                default: return false;
            }
        }

        private static bool IsExceptionType(TypeReference type) => type.FullName == "System.Exception" && ScalarPlatformType(type);

        private static string ErrorMessage(ManagedVm vm, ModuleDefinition module, object value)
        {
            var type = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary);
            var getter = new MethodReference("get_Message", module.TypeSystem.String, type) { HasThis = true };
            return (string?)vm.Call(getter, GenericContext.Empty, value, [], true) ?? string.Empty;
        }

        private static string AggregateMessage(ManagedVm vm, ModuleDefinition module, AggregateException error, AggregateState? state)
        {
            if (state?.Title == null)
            {
                return error.Message;
            }

            var text = new StringBuilder(state.Title);
            foreach (var child in error.InnerExceptions)
            {
                var part = ErrorMessage(vm, module, GuestError(child));
                if (text.Length + (long)part.Length + 3 > MaxCollectionLength)
                {
                    throw new VmLimitException("Aggregate exception message exceeds the mod size limit.");
                }

                vm.ChargeBlock(part.Length);
                text.Append(" (").Append(part).Append(')');
            }
            return text.ToString();
        }
    }
}
