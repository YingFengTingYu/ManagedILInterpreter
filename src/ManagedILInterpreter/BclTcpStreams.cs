using System.Net.Sockets;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private const int MaxPendingTcpBufferBytes = 8 * MaxBlockBytes;
        private int pendingTcpBufferBytes;

        internal Action ReserveTcpBuffer(int bytes)
        {
            if (bytes > MaxPendingTcpBufferBytes - pendingTcpBufferBytes)
            {
                throw new VmLimitException("Pending network stream buffers exceed the VM byte budget.");
            }

            pendingTcpBufferBytes += bytes;
            return () => pendingTcpBufferBytes -= bytes;
        }
    }

    internal static partial class ManagedBcl
    {
        private const string NetworkStreamName = "System.Net.Sockets.NetworkStream";
        private const string SocketName = "System.Net.Sockets.Socket";
        private const string SocketShutdownName = "System.Net.Sockets.SocketShutdown";
        private const string StreamName = "System.IO.Stream";
        private const string MemoryStreamName = "System.IO.MemoryStream";

        internal sealed record NetworkStreamValue(TypeReference Type, NetworkStream Stream, TcpClientValue Owner) : IFrameworkValue;
        internal sealed record SocketValue(TypeReference Type, TcpClientValue Owner) : IFrameworkValue;

        private static bool SocketContract(TypeReference type, string name) =>
            CapabilityType(type, name, "System.Net.Sockets") || type is not TypeSpecification && type.FullName == name &&
            PackageAssemblies.Scope(type) is { Name: "System" } scope && PackageAssemblies.IsFramework(scope);

        private static bool IsTcpStreamDispose(MethodReference method) =>
            method.HasThis && ValidScalarSignature(method) && method.FullName == "System.Void System.IDisposable::Dispose()";

        private static bool IsStreamDisposeAsync(MethodReference method) =>
            method.Name == "DisposeAsync" && method.Parameters.Count == 0 && method.ReturnType.FullName == ValueTaskName &&
            TaskContractType(method.ReturnType);

        internal static bool IsTcpStreamApi(MethodReference method)
        {
            if (!IsTcpInstanceSignature(method))
            {
                return false;
            }

            var type = method.DeclaringType;
            var returns = method.ReturnType;
            var parameters = method.Parameters;
            if (SocketContract(type, TcpClientName))
            {
                return parameters.Count == 0 && method.Name switch
                {
                    "GetStream" => SocketContract(returns, NetworkStreamName),
                    "get_Client" => SocketContract(returns, SocketName),
                    "get_Connected" => CapabilityType(returns, "System.Boolean"),
                    "get_Available" => CapabilityType(returns, "System.Int32"),
                    "Close" or "Dispose" => CapabilityType(returns, "System.Void"),
                    _ => false
                };
            }
            if (SocketContract(type, SocketName))
            {
                return CapabilityType(returns, "System.Void") && method.Name switch
                {
                    "Shutdown" => parameters is [{ ParameterType: var direction }] && SocketContract(direction, SocketShutdownName),
                    "Close" or "Dispose" => parameters.Count == 0,
                    _ => false
                };
            }
            if (!SocketContract(type, NetworkStreamName))
            {
                return false;
            }
            return IsStreamAsyncIo(method) || IsStreamDisposeAsync(method) ||
                parameters.Count == 0 && method.Name switch
                {
                    "get_CanRead" or "get_CanWrite" or "get_CanSeek" or "get_CanTimeout" or "get_DataAvailable" =>
                        CapabilityType(returns, "System.Boolean"),
                    "Close" or "Dispose" or "Flush" => CapabilityType(returns, "System.Void"),
                    _ => false
                };
        }

        internal static bool IsBufferedStreamAsyncApi(MethodReference method) =>
            IsTcpInstanceSignature(method) && ScalarPlatformType(method.DeclaringType) &&
            method.DeclaringType.FullName is StreamName or MemoryStreamName && (IsStreamAsyncIo(method) || IsStreamDisposeAsync(method));

        private static bool IsStreamAsyncIo(MethodReference method)
        {
            var parameters = method.Parameters;
            if (method.Name == "FlushAsync")
            {
                return IsStreamOperationReturn(method.ReturnType, TaskName, read: false) &&
                    (parameters.Count == 0 || parameters is [{ ParameterType: var token }] && IsCancellationToken(token));
            }
            if (method.Name is not ("ReadAsync" or "WriteAsync"))
            {
                return false;
            }

            bool read = method.Name == "ReadAsync";
            if (parameters.Count is 3 or 4)
            {
                return IsStreamOperationReturn(method.ReturnType, TaskName, read) &&
                    IsByteArray(parameters[0].ParameterType) && CapabilityType(parameters[1].ParameterType, "System.Int32") &&
                    CapabilityType(parameters[2].ParameterType, "System.Int32") &&
                    (parameters.Count == 3 || IsCancellationToken(parameters[3].ParameterType));
            }
            return parameters is [{ ParameterType: var memory }, { ParameterType: var cancellation }] &&
                IsByteMemory(memory, read ? MemoryName : ReadOnlyMemoryName) && IsCancellationToken(cancellation) &&
                IsStreamOperationReturn(method.ReturnType, ValueTaskName, read);
        }

        private static bool IsStreamOperationReturn(TypeReference type, string awaitable, bool read) =>
            TaskContractType(type) && (read
                ? type is GenericInstanceType { GenericArguments: [var item] } && OpenName(type) == awaitable + "`1" &&
                    CapabilityType(item, "System.Int32")
                : type is not TypeSpecification && type.FullName == awaitable);

        private static bool TryTcpStream(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is MemoryBuffer memory && (IsBufferedStreamAsyncApi(method) ||
                IsTcpInstanceSignature(method) && CapabilityType(method.DeclaringType, "System.IAsyncDisposable") && IsStreamDisposeAsync(method)))
            {
                if (method.Name == "DisposeAsync")
                {
                    memory.Stream.Dispose();
                    result = new GuestAwaitable(method.ReturnType, null, null);
                    return true;
                }
                result = InvokeStreamAsync(vm, method, memory.Stream, args);
                return true;
            }
            var owner = target switch
            {
                TcpClientValue client => client,
                NetworkStreamValue stream => stream.Owner,
                SocketValue socket => socket.Owner,
                _ => null
            };
            if (owner == null || !ReferenceEquals(owner.Session, vm.LoopbackTcp))
            {
                return false;
            }
            if (IsTcpStreamDispose(method))
            {
                owner.Session.Close(owner);
                return true;
            }
            string declaring = method.DeclaringType.FullName;
            if (target is TcpClientValue tcp && SocketContract(method.DeclaringType, TcpClientName) && IsTcpStreamApi(method))
            {
                switch (method.Name)
                {
                    case "Close" or "Dispose":
                        owner.Session.Close(owner);
                        return true;
                    case "get_Connected":
                        result = tcp.Client.Connected;
                        return true;
                }
                owner.Session.RequireOwned(owner);
                switch (method.Name)
                {
                    case "GetStream":
                        var stream = tcp.Client.GetStream();
                        result = tcp.Stream ??= new NetworkStreamValue(method.ReturnType, stream, tcp);
                        return true;
                    case "get_Client":
                        result = tcp.Socket ??= new SocketValue(method.ReturnType, tcp);
                        return true;
                    case "get_Available":
                        result = tcp.Client.Available;
                        return true;
                }
            }
            if (target is SocketValue && SocketContract(method.DeclaringType, SocketName) && IsTcpStreamApi(method))
            {
                if (method.Name == "Shutdown")
                {
                    owner.Session.RequireOwned(owner);
                    var direction = args[0] is GuestEnum value ? value.Value : args[0];
                    owner.Client.Client.Shutdown((SocketShutdown)Convert.ToInt32(direction));
                }
                else
                {
                    owner.Session.Close(owner);
                }
                return true;
            }
            if (target is not NetworkStreamValue network)
            {
                return false;
            }

            bool baseStream = declaring == StreamName && ScalarPlatformType(method.DeclaringType);
            bool networkStream = SocketContract(method.DeclaringType, NetworkStreamName);
            bool asyncDispose = IsTcpInstanceSignature(method) && CapabilityType(method.DeclaringType, "System.IAsyncDisposable") &&
                IsStreamDisposeAsync(method);
            if (!(networkStream && IsTcpStreamApi(method) || baseStream && (IsMemoryIO(method) || IsBufferedStreamAsyncApi(method)) || asyncDispose))
            {
                return false;
            }

            var streamValue = network.Stream;
            switch (method.Name)
            {
                case "Dispose" or "Close":
                    owner.Session.Close(owner);
                    return true;
                case "DisposeAsync":
                    owner.Session.Close(owner);
                    result = new GuestAwaitable(method.ReturnType, null, null);
                    return true;
                case "get_CanRead": result = streamValue.CanRead; return true;
                case "get_CanWrite": result = streamValue.CanWrite; return true;
                case "get_CanSeek": result = streamValue.CanSeek; return true;
                case "get_CanTimeout": result = streamValue.CanTimeout; return true;
                case "get_DataAvailable": result = streamValue.DataAvailable; return true;
                case "Flush": streamValue.Flush(); return true;
                case "get_Length": result = streamValue.Length; return true;
                case "get_Position": result = streamValue.Position; return true;
                case "set_Position": streamValue.Position = (long)args[0]!; return true;
                case "Seek": result = streamValue.Seek((long)args[0]!, (SeekOrigin)(int)args[1]!); return true;
                case "SetLength": streamValue.SetLength((long)args[0]!); return true;
                case "Read" or "ReadByte" or "Write" or "WriteByte":
                    throw new NotSupportedException("Mod network streams require asynchronous reads and writes.");
            }
            if (!IsStreamAsyncIo(method))
            {
                return false;
            }

            owner.Session.RequireOwned(owner);
            result = InvokeStreamAsync(vm, method, streamValue, args);
            return true;
        }

        private static object InvokeStreamAsync(ManagedVm vm, MethodReference method, Stream stream, object?[] args)
        {
            var resultType = method.ReturnType;
            object? token = method.Parameters.Count > 0 && IsCancellationToken(method.Parameters[^1].ParameterType) ? args[^1] : null;
            if (method.Name == "FlushAsync")
            {
                return HostTask(vm, resultType, token, ct => new ValueTask(stream.FlushAsync(ct)));
            }

            Memory<byte> buffer;
            if (args.Length <= 2)
            {
                if (args[0] is not MemoryView bytes || !Matches(bytes.Type, method.Parameters[0].ParameterType) ||
                    bytes.Storage is not (null or byte[]))
                {
                    throw new ArgumentException("Expected a byte memory buffer.", "buffer");
                }
                buffer = ((byte[]?)bytes.Storage).AsMemory(bytes.Start, bytes.Length);
            }
            else
            {
                var array = (byte[]?)args[0] ?? throw new ArgumentNullException("buffer");
                int offset = (int)args[1]!, count = (int)args[2]!;
                PortableHostGuards.ThrowIfNegative(offset);
                PortableHostGuards.ThrowIfNegative(count);
                if (count > array.Length - offset)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }
                buffer = array.AsMemory(offset, count);
            }
            vm.ChargeBlock(buffer.Length);
            bool read = method.Name == "ReadAsync";
            if (stream is MemoryStream memory)
            {
                // This stream completes I/O synchronously on the VM thread.
                if (!read)
                {
                    CheckWrite(memory, buffer.Length);
                    return HostTask(vm, resultType, token, ct => memory.WriteAsync(buffer, ct));
                }
                return HostTask(vm, resultType, token, ct => memory.ReadAsync(buffer, ct), count => count);
            }

            // Socket I/O owns a host buffer. The guest array only changes on VM settlement.
            var release = vm.ReserveTcpBuffer(buffer.Length);
            if (!read)
            {
                return HostTask(vm, resultType, token, ct => ct.IsCancellationRequested
                    ? PortableHostTextIO.FromCanceled(ct) : stream.WriteAsync(buffer.ToArray(), ct), release: release);
            }

            byte[]? incoming = null;
            return HostTask(vm, resultType, token, ct =>
            {
                if (ct.IsCancellationRequested)
                {
                    return PortableHostTextIO.FromCanceled<int>(ct);
                }
                incoming = new byte[buffer.Length];
                return stream.ReadAsync(incoming.AsMemory(), ct);
            }, count =>
            {
                incoming.AsSpan(0, count).CopyTo(buffer.Span);
                return count;
            }, release: release);
        }
    }
}
