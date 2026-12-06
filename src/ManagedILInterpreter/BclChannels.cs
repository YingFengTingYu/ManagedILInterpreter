using System.Threading.Channels;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ChannelsNamespace = "System.Threading.Channels";
        private const string ChannelName = ChannelsNamespace + ".Channel";
        private const string ChannelReaderName = ChannelsNamespace + ".ChannelReader`1";
        private const string ChannelWriterName = ChannelsNamespace + ".ChannelWriter`1";
        private const string ChannelOptionsName = ChannelsNamespace + ".ChannelOptions";
        private const string BoundedChannelOptionsName = ChannelsNamespace + ".BoundedChannelOptions";
        private const string UnboundedChannelOptionsName = ChannelsNamespace + ".UnboundedChannelOptions";
        private const string ChannelFullModeName = ChannelsNamespace + ".BoundedChannelFullMode";
        private const string ChannelClosedName = ChannelsNamespace + ".ChannelClosedException";

        private static bool ChannelContract(TypeReference type, string name) => CapabilityType(type, name, ChannelsNamespace);

        private static bool ChannelGeneric(TypeReference type, string name, int arity) =>
            type is GenericInstanceType instance && instance.GenericArguments.Count == arity && ChannelContract(instance.ElementType, name);

        internal static bool IsChannelApi(MethodReference method)
        {
            if (ChannelContract(method.DeclaringType, ChannelName))
            {
                return IsChannelFactory(method);
            }
            if (!CancellationSignature(method))
            {
                return false;
            }

            var owner = method.DeclaringType;
            var parameters = method.Parameters;
            var returns = method.ReturnType;
            bool Void() => CapabilityType(returns, "System.Void");
            bool Boolean() => CapabilityType(returns, "System.Boolean");
            bool NoArgs() => parameters.Count == 0;
            bool Token() => parameters is [{ ParameterType: var token }] && IsCancellationToken(token);
            bool ExceptionType(TypeReference type) => CapabilityType(type, "System.Exception");

            if (ChannelContract(owner, ChannelOptionsName))
            {
                return method.HasThis && method.Name switch
                {
                    ".ctor" => NoArgs() && Void(),
                    "get_SingleReader" or "get_SingleWriter" or "get_AllowSynchronousContinuations" => NoArgs() && Boolean(),
                    "set_SingleReader" or "set_SingleWriter" or "set_AllowSynchronousContinuations" => Void() &&
                        parameters is [{ ParameterType: var flag }] && CapabilityType(flag, "System.Boolean"),
                    _ => false
                };
            }
            if (ChannelContract(owner, BoundedChannelOptionsName))
            {
                return method.HasThis && method.Name switch
                {
                    ".ctor" or "set_Capacity" => Void() && parameters is [{ ParameterType: var capacity }] && CapabilityType(capacity, "System.Int32"),
                    "get_Capacity" => NoArgs() && CapabilityType(returns, "System.Int32"),
                    "get_FullMode" => NoArgs() && ChannelContract(returns, ChannelFullModeName),
                    "set_FullMode" => Void() && parameters is [{ ParameterType: var mode }] && ChannelContract(mode, ChannelFullModeName),
                    _ => false
                };
            }
            if (ChannelContract(owner, UnboundedChannelOptionsName))
            {
                return method.HasThis && method.Name == ".ctor" && NoArgs() && Void();
            }
            if (ChannelContract(owner, ChannelClosedName))
            {
                bool Message(TypeReference type) => CapabilityType(type, "System.String");
                return method.HasThis && method.Name == ".ctor" && Void() && parameters switch
                {
                    [] => true,
                    [{ ParameterType: var one }] => Message(one) || ExceptionType(one),
                    [{ ParameterType: var message }, { ParameterType: var inner }] => Message(message) && ExceptionType(inner),
                    _ => false
                };
            }
            if (owner is not GenericInstanceType instance)
            {
                return false;
            }

            bool Slot(TypeReference value, int index = 0) => value is GenericParameter { Type: GenericParameterType.Type } slot
                ? slot.Position == index : Matches(value, instance.GenericArguments[index]);
            bool Awaitable(string name) => returns is not TypeSpecification && returns.FullName == name && TaskContractType(returns);
            bool ValueResult(out TypeReference item)
            {
                if (returns is GenericInstanceType { GenericArguments: [var value] } && OpenName(returns) == ValueTaskName + "`1" &&
                    TaskContractType(returns))
                {
                    item = value;
                    return true;
                }
                item = returns;
                return false;
            }
            bool Wait() => Token() && ValueResult(out var flag) && CapabilityType(flag, "System.Boolean");

            if (ChannelGeneric(owner, ChannelName + "`2", 2))
            {
                bool ReadSide() => ChannelGeneric(returns, ChannelReaderName, 1) && Slot(((GenericInstanceType)returns).GenericArguments[0], 1);
                bool WriteSide() => ChannelGeneric(returns, ChannelWriterName, 1) && Slot(((GenericInstanceType)returns).GenericArguments[0]);
                return method.Name switch
                {
                    "get_Reader" => method.HasThis && NoArgs() && ReadSide(),
                    "get_Writer" => method.HasThis && NoArgs() && WriteSide(),
                    "op_Implicit" => !method.HasThis && (ReadSide() || WriteSide()) && parameters is [{ ParameterType: var channel }] &&
                        ChannelGeneric(channel, ChannelName + "`2", 2) && Slot(((GenericInstanceType)channel).GenericArguments[0]) &&
                        Slot(((GenericInstanceType)channel).GenericArguments[1], 1),
                    _ => false
                };
            }
            if (!method.HasThis)
            {
                return false;
            }
            if (ChannelGeneric(owner, ChannelReaderName, 1))
            {
                return method.Name switch
                {
                    "get_Completion" => NoArgs() && Awaitable(TaskName),
                    "get_CanCount" or "get_CanPeek" => NoArgs() && Boolean(),
                    "get_Count" => NoArgs() && CapabilityType(returns, "System.Int32"),
                    "TryRead" or "TryPeek" => Boolean() && parameters is [{ ParameterType: ByReferenceType address }] && Slot(address.ElementType),
                    "ReadAsync" => Token() && ValueResult(out var item) && Slot(item),
                    "WaitToReadAsync" => Wait(),
                    _ => false
                };
            }
            return ChannelGeneric(owner, ChannelWriterName, 1) && method.Name switch
            {
                "Complete" => Void() && parameters is [{ ParameterType: var error }] && ExceptionType(error),
                "TryComplete" => Boolean() && parameters is [{ ParameterType: var error }] && ExceptionType(error),
                "TryWrite" => Boolean() && parameters is [{ ParameterType: var item }] && Slot(item),
                "WriteAsync" => Awaitable(ValueTaskName) && parameters is [{ ParameterType: var item }, { ParameterType: var token }] &&
                    Slot(item) && IsCancellationToken(token),
                "WaitToWriteAsync" => Wait(),
                _ => false
            };
        }

        private static bool IsChannelFactory(MethodReference method)
        {
            if (method.HasThis || method.ExplicitThis || method.CallingConvention is not (MethodCallingConvention.Default or MethodCallingConvention.Generic) ||
                method is not GenericInstanceMethod { GenericArguments: [var element], ElementMethod.GenericParameters.Count: 1 } ||
                !ChannelGeneric(method.ReturnType, ChannelName + "`1", 1))
            {
                return false;
            }
            bool Slot(TypeReference type) => IsMethodSlot(type) || Matches(type, element);
            if (!Slot(((GenericInstanceType)method.ReturnType).GenericArguments[0]))
            {
                return false;
            }

            return method.Name switch
            {
                "CreateUnbounded" => method.Parameters.Count == 0 || method.Parameters is [{ ParameterType: var options }] &&
                    ChannelContract(options, UnboundedChannelOptionsName),
                "CreateBounded" => method.Parameters switch
                {
                    [{ ParameterType: var parameter }] => CapabilityType(parameter, "System.Int32") || ChannelContract(parameter, BoundedChannelOptionsName),
                    [{ ParameterType: var options }, { ParameterType: GenericInstanceType { GenericArguments: [var callbackItem] } callback }] =>
                        ChannelContract(options, BoundedChannelOptionsName) && CapabilityType(callback.ElementType, "System.Action`1") && Slot(callbackItem),
                    _ => false
                },
                _ => false
            };
        }

        private sealed record GuestChannelOptions(TypeReference Type, ChannelOptions Options) : IFrameworkValue;

        private static bool IsChannelInstance(object? value, TypeReference type) => value switch
        {
            ChannelClosedException => ChannelContract(type, ChannelClosedName) &&
                FrameworkTypeDefinition(type)?.Module.Assembly.Name.Name == ChannelsNamespace,
            GuestChannelOptions => ChannelContract(type, ChannelOptionsName),
            GuestChannel channel when ChannelGeneric(type, ChannelName + "`2", 2) =>
                ((GenericInstanceType)type).GenericArguments.All(argument => Matches(argument, channel.Element)),
            _ => false
        };

        private static bool TryChannel(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!IsChannelApi(method))
            {
                return false;
            }

            if (ChannelContract(method.DeclaringType, ChannelName))
            {
                var type = (GenericInstanceType)method.ReturnType;
                var options = args.Length == 0 ? null : args[0] switch
                {
                    int capacity => new BoundedChannelOptions(capacity),
                    GuestChannelOptions supplied => supplied.Options,
                    null => throw new ArgumentNullException("options"),
                    _ => throw new InvalidCastException()
                };
                var bounded = options as BoundedChannelOptions;
                result = new GuestChannel(type, bounded?.Capacity, bounded?.FullMode ?? BoundedChannelFullMode.Wait,
                    options?.SingleReader == true, options?.AllowSynchronousContinuations == true,
                    args.Length == 2 ? (BclDelegate?)args[1] : null);
                return true;
            }

            if (method.Name == ".ctor" && (construct || target is GuestObject))
            {
                if (ChannelContract(method.DeclaringType, ChannelClosedName))
                {
                    var error = args.Length switch
                    {
                        0 => new ChannelClosedException(),
                        1 when method.Parameters[0].ParameterType.MetadataType == MetadataType.String => new ChannelClosedException((string?)args[0]),
                        1 => new ChannelClosedException(AsException(args[0])),
                        _ => new ChannelClosedException((string?)args[0], AsException(args[1]))
                    };
                    if (target is GuestObject derived)
                    {
                        derived.FrameworkBase = error;
                        derived.ExceptionState = new(error.Message, error.InnerException is { } inner ? GuestError(inner) : null);
                        derived.ExceptionHResult = error.HResult;
                    }
                    else
                    {
                        result = error;
                    }
                    return true;
                }

                ChannelOptions options = args.Length == 1 ? new BoundedChannelOptions((int)args[0]!) : new UnboundedChannelOptions();
                var wrapper = new GuestChannelOptions(method.DeclaringType, options);
                if (target is GuestObject guestOptions)
                {
                    guestOptions.FrameworkBase = wrapper;
                }
                else
                {
                    result = wrapper;
                }
                return true;
            }

            if ((target is GuestObject guest ? guest.FrameworkBase : target) is GuestChannelOptions settings)
            {
                return TryChannelOptions(method.Name, settings.Options, args, out result);
            }
            if (method.Name == "op_Implicit")
            {
                target = args[0] ?? throw new NullReferenceException();
            }
            if (target is GuestChannel channel && IsChannelInstance(channel, method.DeclaringType))
            {
                result = method.Name == "get_Reader" || OpenName(method.ReturnType) == ChannelReaderName ? channel.Reader : channel.Writer;
                return true;
            }
            if (target is GuestChannelReader reader && Matches(reader.Type, method.DeclaringType))
            {
                switch (method.Name)
                {
                    case "get_Completion": result = reader.Owner.Completion; return true;
                    case "get_CanCount": result = reader.Owner.CanCount; return true;
                    case "get_CanPeek": result = true; return true;
                    case "get_Count": result = reader.Owner.Count; return true;
                    case "WaitToReadAsync": result = reader.Owner.WaitToRead(vm, method.ReturnType, args[0]); return true;
                    case "ReadAsync": result = reader.Owner.ReadAsync(vm, method.ReturnType, args[0]); return true;
                    case "TryRead" or "TryPeek":
                        var address = args[0] as VmReference ?? throw new NullReferenceException();
                        bool found = method.Name == "TryRead" ? reader.TryRead(vm, out var item) : reader.Owner.TryPeek(vm, out item);
                        address.Value = found ? item : vm.Default(reader.Element, GenericContext.Empty);
                        result = found;
                        return true;
                }
            }
            if (target is GuestChannelWriter writer && Matches(writer.Type, method.DeclaringType))
            {
                switch (method.Name)
                {
                    case "Complete":
                        if (!writer.Owner.TryComplete(vm, args[0]))
                        {
                            throw new ChannelClosedException();
                        }
                        return true;
                    case "TryComplete": result = writer.Owner.TryComplete(vm, args[0]); return true;
                    case "TryWrite": result = writer.Owner.TryWrite(vm, args[0]); return true;
                    case "WaitToWriteAsync": result = writer.Owner.WaitToWrite(vm, method.ReturnType, args[0]); return true;
                    case "WriteAsync": result = writer.Owner.WriteAsync(vm, method.ReturnType, args[0], args[1]); return true;
                }
            }
            return false;
        }

        private static bool TryChannelOptions(string name, ChannelOptions options, object?[] args, out object? result)
        {
            result = null;
            switch (name)
            {
                case "get_SingleReader": result = options.SingleReader; return true;
                case "set_SingleReader": options.SingleReader = (bool)args[0]!; return true;
                case "get_SingleWriter": result = options.SingleWriter; return true;
                case "set_SingleWriter": options.SingleWriter = (bool)args[0]!; return true;
                case "get_AllowSynchronousContinuations": result = options.AllowSynchronousContinuations; return true;
                case "set_AllowSynchronousContinuations": options.AllowSynchronousContinuations = (bool)args[0]!; return true;
            }
            if (options is not BoundedChannelOptions bounded)
            {
                return false;
            }

            switch (name)
            {
                case "get_Capacity": result = bounded.Capacity; return true;
                case "set_Capacity": bounded.Capacity = (int)args[0]!; return true;
                case "get_FullMode": result = (int)bounded.FullMode; return true;
                case "set_FullMode":
                    bounded.FullMode = (BoundedChannelFullMode)Convert.ToInt32(args[0] is GuestEnum mode ? mode.Value : args[0]);
                    return true;
                default: return false;
            }
        }
    }
}
