using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        internal IReadOnlyList<IPEndPoint> LoopbackTcpEndpoints { get; init; } = [];
    }

    internal partial class ManagedVm
    {
        internal ManagedBcl.TcpListenerSession? LoopbackTcp { get; } =
            profile.LoopbackTcpEndpoints.Count == 0 ? null : new(profile.LoopbackTcpEndpoints);
    }

    internal static partial class ManagedBcl
    {
        private const string TcpListenerName = "System.Net.Sockets.TcpListener";
        private const string TcpClientName = "System.Net.Sockets.TcpClient";
        private const string IpAddressName = "System.Net.IPAddress";
        private const string IpEndPointName = "System.Net.IPEndPoint";
        private const string EndPointName = "System.Net.EndPoint";

        private static bool IsIpType(TypeReference type, string name) =>
            CapabilityType(type, name, "System.Net.Primitives") || type is not TypeSpecification && type.FullName == name &&
            PackageAssemblies.Scope(type) is { Name: "System" } scope && PackageAssemblies.IsFramework(scope);

        private static bool IsTcpInstanceSignature(MethodReference method) => method.HasThis && !method.ExplicitThis &&
            method.CallingConvention == MethodCallingConvention.Default && method is not MethodSpecification && !method.HasGenericParameters;

        internal static bool IsTcpListenerApi(MethodReference method)
        {
            if (!IsTcpInstanceSignature(method) || !SocketContract(method.DeclaringType, TcpListenerName))
            {
                return false;
            }

            var parameters = method.Parameters;
            var returns = method.ReturnType;
            bool ReturnsVoid() => CapabilityType(returns, "System.Void");
            bool AcceptsClients(string awaitable) => returns is GenericInstanceType { GenericArguments.Count: 1 } generic &&
                OpenName(generic) == awaitable && TaskContractType(generic) && SocketContract(generic.GenericArguments[0], TcpClientName);
            return method.Name switch
            {
                ".ctor" => ReturnsVoid() && (parameters is [{ ParameterType: var endpoint }] && IsIpType(endpoint, IpEndPointName) ||
                    parameters is [{ ParameterType: var address }, { ParameterType: var port }] &&
                    IsIpType(address, IpAddressName) && CapabilityType(port, "System.Int32")),
                "Start" => ReturnsVoid() && (parameters.Count == 0 || parameters is [{ ParameterType: var backlog }] &&
                    CapabilityType(backlog, "System.Int32")),
                "Stop" or "Dispose" => parameters.Count == 0 && ReturnsVoid(),
                "get_LocalEndpoint" => parameters.Count == 0 && IsIpType(returns, EndPointName),
                "Pending" => parameters.Count == 0 && CapabilityType(returns, "System.Boolean"),
                "AcceptTcpClientAsync" => parameters.Count == 0 && AcceptsClients(TaskName + "`1") ||
                    parameters is [{ ParameterType: var token }] && IsCancellationToken(token) && AcceptsClients(ValueTaskName + "`1"),
                _ => false
            };
        }

        private static bool IsTcpListenerDisposeInterface(MethodReference method) => IsTcpInstanceSignature(method) &&
            method.Name == "Dispose" && method.Parameters.Count == 0 && CapabilityType(method.ReturnType, "System.Void") &&
            CapabilityType(method.DeclaringType, "System.IDisposable");

        private static bool TryTcpListener(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (vm.LoopbackTcp is not { } session || !(IsTcpListenerApi(method) ||
                target is TcpListenerValue && IsTcpListenerDisposeInterface(method)))
            {
                return false;
            }

            if (method.Name == ".ctor" && construct)
            {
                var endpoint = args.Length == 1
                    ? CreateListenerEndpoint((EndpointValue?)args[0] ?? throw new ArgumentNullException("localEP"))
                    : new IPEndPoint(CopyIpAddress(((AddressValue?)args[0] ?? throw new ArgumentNullException("localaddr")).Address), (int)args[1]!);
                var listener = session.Create(endpoint);
                result = new TcpListenerValue(method.DeclaringType, listener, session);
                return true;
            }

            if (target is not TcpListenerValue handle || !ReferenceEquals(handle.Session, session))
            {
                return false;
            }

            var native = handle.Listener;
            switch (method.Name)
            {
                case "Start":
                    session.Start(native, args.Length == 0 ? null : (int)args[0]!);
                    return true;
                case "Stop":
                case "Dispose":
                    session.Stop(native);
                    return true;
                case "get_LocalEndpoint":
                    var endpoint = (IPEndPoint)native.LocalEndpoint;
                    var returnType = method.ReturnType;
                    var ipType = new TypeReference("System.Net", "IPAddress", returnType.Module, returnType.Scope);
                    var endpointType = new TypeReference("System.Net", "IPEndPoint", returnType.Module, returnType.Scope);
                    result = new EndpointValue(endpointType, new AddressValue(ipType, CopyIpAddress(endpoint.Address)), endpoint.Port);
                    return true;
                case "Pending":
                    result = native.Pending();
                    return true;
                case "AcceptTcpClientAsync":
                    var clientType = ((GenericInstanceType)method.ReturnType).GenericArguments[0];
                    session.ReserveAccept();
                    result = HostTask(vm, method.ReturnType, args.Length == 0 ? null : args[0], token => PortableListenerAccept.AcceptAsync(native, token),
                        client => session.TrackClient(clientType, client), static client => client.Dispose(), session.ReleaseAccept);
                    return true;
                default:
                    return false;
            }
        }

        private static IPEndPoint CreateListenerEndpoint(EndpointValue endpoint) =>
            new(CopyIpAddress(endpoint.Address.Address), endpoint.Port);

        internal static IPAddress CopyIpAddress(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPAddress(address.GetAddressBytes(), address.ScopeId)
            : new IPAddress(address.GetAddressBytes());

        private sealed record TcpListenerValue(TypeReference Type, TcpListener Listener, TcpListenerSession Session) : IFrameworkValue;

        internal sealed class TcpClientValue(TypeReference type, TcpClient client, TcpListenerSession session) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal TcpClient Client => client;
            internal TcpListenerSession Session => session;
            internal NetworkStreamValue? Stream { get; set; }
            internal SocketValue? Socket { get; set; }
        }

        internal sealed class TcpListenerSession(IReadOnlyList<IPEndPoint> endpoints) : IDisposable
        {
            private const int MaxOpenSockets = 256;
            private readonly HashSet<TcpListener> listeners = [];
            private readonly HashSet<TcpClientValue> clients = [];
            private int reservedAccepts;
            private bool disposed;

            internal TcpListener Create(IPEndPoint endpoint)
            {
                PortableHostGuards.ThrowIfDisposed(disposed, this);
                if (!endpoints.Contains(endpoint))
                {
                    throw new UnauthorizedAccessException("The game has not allowed this TCP listener endpoint.");
                }

                if (PortableHostPlatform.IsBrowser())
                {
                    throw new PlatformNotSupportedException("The browser does not support TCP listeners.");
                }

                RequireSocketCapacity();
                return CreateNativeListener(endpoint);
            }

#if !NETSTANDARD2_0
            [UnsupportedOSPlatform("browser")]
#endif
            private TcpListener CreateNativeListener(IPEndPoint endpoint)
            {
                var listener = new TcpListener(endpoint);
                try
                {
                    listeners.Add(listener);
                    return listener;
                }
                catch
                {
                    listener.Stop();
                    throw;
                }
            }

            internal void Start(TcpListener listener, int? backlog)
            {
                PortableHostGuards.ThrowIfNegative(backlog.GetValueOrDefault(), nameof(backlog));
                if (!listeners.Contains(listener))
                {
                    RequireSocketCapacity();
                    listeners.Add(listener);
                }

                try
                {
                    if (backlog is { } count)
                    {
                        listener.Start(count);
                    }
                    else
                    {
                        listener.Start();
                    }
                }
                catch
                {
                    Stop(listener);
                    throw;
                }
            }

            internal void Stop(TcpListener listener)
            {
                listener.Stop();
                listeners.Remove(listener);
            }

            internal TcpClientValue TrackClient(TypeReference type, TcpClient client)
            {
                PortableHostGuards.ThrowIfDisposed(disposed, this);
                var value = new TcpClientValue(type, client, this);
                clients.Add(value);
                return value;
            }

            internal void ReserveAccept()
            {
                // The OS can finish an accept before the VM projects the client.
                RequireSocketCapacity();
                reservedAccepts++;
            }

            internal void ReleaseAccept() => reservedAccepts--;

            private void RequireSocketCapacity()
            {
                PortableHostGuards.ThrowIfDisposed(disposed, this);
                if (listeners.Count + clients.Count + reservedAccepts >= MaxOpenSockets)
                {
                    throw new VmLimitException("Too many open or pending mod TCP sockets.");
                }
            }

            internal void RequireOwned(TcpClientValue value) => PortableHostGuards.ThrowIfDisposed(!clients.Contains(value), value.Client);

            internal void Close(TcpClientValue value)
            {
                if (clients.Remove(value))
                {
                    value.Client.Dispose();
                }
            }

            public void Dispose()
            {
                disposed = true;
                foreach (var listener in listeners)
                {
                    listener.Stop();
                }

                listeners.Clear();
                foreach (var value in clients)
                {
                    value.Client.Dispose();
                }

                clients.Clear();
            }
        }
    }
}
