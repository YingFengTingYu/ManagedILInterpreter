using System.Net;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal readonly Dictionary<IPAddress, ManagedBcl.AddressValue> AddressConstants = new(PortableIdentityComparer.Instance);
    }

    internal static partial class ManagedBcl
    {
        private sealed class GuestUri(TypeReference type, Uri value) : IFrameworkValue
        {
            public TypeReference Type => type;
            public Uri Value => value;
            public override string ToString() => Value.ToString();
            public override bool Equals(object? other) => other is GuestUri uri && Value.Equals(uri.Value);
            public override int GetHashCode() => Value.GetHashCode();
        }

        // Custom registered UriParser subclasses can execute host code during parsing. Only the built-in
        // parsers or a relative path may be used. A single leading drive letter denotes a file URI.
        private static void CheckUriScheme(string? address)
        {
            if (address is null)
            {
                return;
            }

            var text = address.AsSpan().TrimStart();
            int colon = text.IndexOf(':');
            if (colon <= 1)
            {
                return;
            }

            var scheme = text[..colon];
            if (!PortableHostUtilities.IsAsciiLetter(scheme[0]))
            {
                return;
            }

            foreach (var c in scheme)
            {
                if (!(PortableHostUtilities.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
                {
                    return;
                }
            }

            if (scheme.Length > 8 || scheme.ToString().ToLowerInvariant() is not ("http" or "https" or "ws" or "wss" or "ftp" or
                                "file" or "mailto" or "news" or "nntp" or "gopher" or "ldap" or "net.tcp" or "net.pipe" or "telnet" or "uuid"))
            {
                throw new NotSupportedException("The mod URI parser accepts standard URI schemes and relative paths.");
            }
        }

        private static bool UriContractType(TypeReference type)
        {
            var scope = PackageAssemblies.Scope(type);
            return ScalarPlatformType(type) || scope.Name is "System.Private.Uri" or "System.Net.Primitives" && PackageAssemblies.IsFramework(scope);
        }

        private static bool TryUri(MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (site.CallingConvention != MethodCallingConvention.Default || site.ExplicitThis || site.HasGenericParameters ||
                !UriContractType(site.DeclaringType) || !UriContractType(site.ReturnType) || site.Parameters.Any(p => !UriContractType(p.ParameterType)))
            {
                return false;
            }

            if (!site.HasThis && site.FullName == "System.String System.Uri::UnescapeDataString(System.String)")
            {
                result = Uri.UnescapeDataString((string)args[0]!); return true;
            }
            if (!site.HasThis && site.FullName == "System.Boolean System.Uri::TryCreate(System.String,System.UriKind,System.Uri&)")
            {
                var address = (string?)args[0];
                CheckUriScheme(address);
                bool valid = Uri.TryCreate(address, (UriKind)(int)args[1]!, out var parsed);
                ((VmReference)args[2]!).Value = parsed == null ? null : new GuestUri(site.DeclaringType, parsed);
                result = valid; return true;
            }
            if (!site.HasThis && site.FullName is "System.Boolean System.Uri::op_Equality(System.Uri,System.Uri)" or
                "System.Boolean System.Uri::op_Inequality(System.Uri,System.Uri)")
            {
                result = (site.Name == "op_Equality") == Equals(args[0], args[1]);
                return true;
            }
            if (!site.HasThis)
            {
                return false;
            }

            if (construct && site.FullName is "System.Void System.Uri::.ctor(System.String,System.UriKind)" or "System.Void System.Uri::.ctor(System.String)")
            {
                var address = (string)args[0]!;
                CheckUriScheme(address);
                result = new GuestUri(site.DeclaringType, new Uri(address, args.Length == 1 ? UriKind.Absolute : (UriKind)(int)args[1]!));
                return true;
            }
            if (target is not GuestUri guest || args.Length != 0)
            {
                return false;
            }

            result = site.FullName switch
            {
                "System.String System.Uri::ToString()" => guest.Value.ToString(),
                "System.String System.Uri::get_Scheme()" => guest.Value.Scheme,
                "System.String System.Uri::get_Host()" => guest.Value.Host,
                "System.Int32 System.Uri::get_Port()" => guest.Value.Port,
                "System.Boolean System.Uri::get_IsAbsoluteUri()" => guest.Value.IsAbsoluteUri,
                "System.Boolean System.Uri::get_IsDefaultPort()" => guest.Value.IsDefaultPort,
                "System.String System.Uri::get_AbsoluteUri()" => guest.Value.AbsoluteUri,
                "System.String System.Uri::get_OriginalString()" => guest.Value.OriginalString,
                "System.String System.Uri::get_PathAndQuery()" => guest.Value.PathAndQuery,
                "System.String System.Uri::get_AbsolutePath()" => guest.Value.AbsolutePath,
                "System.String System.Uri::get_Query()" => guest.Value.Query,
                "System.String System.Uri::get_Fragment()" => guest.Value.Fragment,
                _ => null
            };
            return result != null;
        }

        internal static bool IsEndpointValueApi(MethodReference site)
        {
            if (site.CallingConvention != MethodCallingConvention.Default || site.ExplicitThis || site.HasGenericParameters ||
                !UriContractType(site.DeclaringType) || !UriContractType(site.ReturnType) || site.Parameters.Any(p => !UriContractType(p.ParameterType)))
            {
                return false;
            }

            return site.FullName switch
            {
                "System.Boolean System.Net.IPAddress::TryParse(System.String,System.Net.IPAddress&)" => !site.HasThis,
                "System.Net.Sockets.AddressFamily System.Net.IPAddress::get_AddressFamily()" or
                "System.Net.Sockets.AddressFamily System.Net.EndPoint::get_AddressFamily()" or
                "System.Net.Sockets.AddressFamily System.Net.IPEndPoint::get_AddressFamily()" => site.HasThis,
                "System.String System.Net.IPAddress::ToString()" or "System.String System.Net.IPEndPoint::ToString()" => site.HasThis,
                "System.Void System.Net.IPEndPoint::.ctor(System.Net.IPAddress,System.Int32)" or
                "System.Net.IPAddress System.Net.IPEndPoint::get_Address()" or "System.Int32 System.Net.IPEndPoint::get_Port()" => site.HasThis,
                _ => false
            };
        }

        // Endpoint values carry guest address data without opening a socket.
        internal sealed class AddressValue(TypeReference type, IPAddress address) : IFrameworkValue
        {
            public TypeReference Type => type;
            public IPAddress Address => address;
            public override string ToString() => Address.ToString();
            public override int GetHashCode() => Address.GetHashCode();
            public override bool Equals(object? other) => other is AddressValue value && Address.Equals(value.Address);
        }
        private sealed class EndpointValue(TypeReference type, AddressValue address, int port) : IFrameworkValue
        {
            public TypeReference Type => type;
            public AddressValue Address => address;
            public int Port => port;
            public override string ToString() => new IPEndPoint(Address.Address, Port).ToString();
            public override int GetHashCode() => HashCode.Combine(Address, Port);
            public override bool Equals(object? other) => other is EndpointValue value && Address.Equals(value.Address) && Port == value.Port;
        }
        private static bool TryEndpointValue(MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            switch (site.Name)
            {
                case "TryParse":
                    var text = (string?)args[0];
                    if (text != null && text.IndexOf('%') is var scope && scope >= 0 &&
                        text.AsSpan(scope + 1).TrimEnd(']').ContainsAnyExceptInRange('0', '9'))
                    {
                        throw new NotSupportedException("Mod IP address scopes must be numeric.");
                    }

                    bool valid = IPAddress.TryParse(text, out var address);
                    ((VmReference)args[1]!).Value = address == null ? null : new AddressValue(((ByReferenceType)site.Parameters[1].ParameterType).ElementType, address);
                    result = valid; return true;
                case ".ctor" when construct:
                    var ip = args[0] as AddressValue ?? throw new ArgumentNullException("address");
                    int port = (int)args[1]!;
                    if ((uint)port > ushort.MaxValue)
                    {
                        throw new ArgumentOutOfRangeException("port");
                    }

                    result = new EndpointValue(site.DeclaringType, ip, port); return true;
                case "get_Address" when target is EndpointValue endpoint: result = endpoint.Address; return true;
                case "get_AddressFamily" when target is AddressValue ipAddress: result = (int)ipAddress.Address.AddressFamily; return true;
                case "get_AddressFamily" when target is EndpointValue endpoint: result = (int)endpoint.Address.Address.AddressFamily; return true;
                case "get_Port" when target is EndpointValue endpoint: result = endpoint.Port; return true;
                case "ToString" when target is AddressValue or EndpointValue: result = target.ToString(); return true;
                default: return false;
            }
        }

        private static bool TryAddressField(ManagedVm vm, FieldReference field, out object? value)
        {
            value = null;
            if (!UriContractType(field.DeclaringType) || !UriContractType(field.FieldType))
            {
                return false;
            }

            if (field.DeclaringType.FullName == "System.Uri" && field.FieldType.MetadataType == MetadataType.String)
            {
                value = field.Name switch
                {
                    "UriSchemeHttp" => Uri.UriSchemeHttp,
                    "UriSchemeHttps" => Uri.UriSchemeHttps,
                    "UriSchemeFile" => Uri.UriSchemeFile,
                    "UriSchemeFtp" => Uri.UriSchemeFtp,
                    "UriSchemeMailto" => Uri.UriSchemeMailto,
                    _ => null
                };
            }
            else if (field.DeclaringType.FullName == "System.Net.IPAddress" && Matches(field.DeclaringType, field.FieldType))
            {
                var address = field.Name switch
                {
                    "Loopback" => IPAddress.Loopback,
                    "IPv6Loopback" => IPAddress.IPv6Loopback,
                    "Any" => IPAddress.Any,
                    "IPv6Any" => IPAddress.IPv6Any,
                    _ => null
                };
                if (address != null)
                {
                    if (!vm.AddressConstants.TryGetValue(address, out var singleton))
                    {
                        vm.AddressConstants.Add(address, singleton = new AddressValue(field.FieldType, address));
                    }

                    value = singleton;
                }
            }
            return value != null;
        }
    }
}
