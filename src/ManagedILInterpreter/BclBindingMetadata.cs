using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record BoundProperty(MappedMethod Getter);
        private sealed class BoundValueType(string ns, string name, ModuleDefinition module, IMetadataScope? scope = null)
            : TypeReference(ns, name, module, scope ?? module.TypeSystem.CoreLibrary, true);
        private sealed record BoundEnumConstant(TypeReference Type, int Number) : IFrameworkValue;
        private static readonly ConditionalWeakTable<TypeReference, BoundValueType> BoundValueTypes = new();

        // In a token operand (ldtoken, box, unbox.any), a TypeRef does not carry the
        // valuetype marker used in a signature. Recover it for supported framework values.
        internal static bool IsBoundEnumType(TypeReference type) => IsTaskEnumType(type) || IsNetworkEnum(type) || IsChannelMode(type) ||
            IsGeneratedEnum(type.FullName) && ScalarPlatformType(type);
        private static bool IsChannelMode(TypeReference type) => type.FullName == "System.Threading.Channels.BoundedChannelFullMode" &&
            FrameworkTypeDefinition(type)?.Module.Assembly.Name.Name == "System.Threading.Channels";
        internal static bool IsWideNumericType(TypeReference type) =>
            type.MetadataType is (MetadataType.Class or MetadataType.ValueType) &&
            IsWideNumericName(type.FullName) && ScalarPlatformType(type);

        internal static string? BoundEnumText(TypeReference type, int number, string? format = null) =>
            IsTaskEnumType(type) ? TaskEnumText(type, number, format) :
                IsNetworkEnum(type) ? NetworkEnumText(type, number, format) :
                IsChannelMode(type) ? ((System.Threading.Channels.BoundedChannelFullMode)number).ToString(format) :
                ScalarPlatformType(type) ? FormatGeneratedEnum(type.FullName, number, format) : null;

        internal static TypeReference CanonicalBoundValue(TypeReference type) =>
            type.MetadataType == MetadataType.Class && (IsBoundEnumType(type) || IsIndexOrRange(type) || IsParameterModifier(type) || IsWideNumericType(type))
                ? BoundValueTypes.GetValue(type, t => new(t.Namespace, t.Name, t.Module, t.Scope)) : type;

        internal static object? BoxBoundEnum(object? value, TypeReference type) => value is int number
            && IsBoundEnumType(type) ? new BoundEnumConstant(type, number) : value;

        internal static bool TryUnwrapBoundEnum(object? value, TypeReference destination, out int number)
        {
            if (value is BoundEnumConstant item && Matches(item.Type, destination)) { number = item.Number; return true; }
            number = 0;
            return false;
        }

        // A module retains its own Cecil type identities. A weak key lets a reloaded mod
        // reclaim all signatures referencing its old module.
        private static readonly ConditionalWeakTable<TypeReference, MappedMethod[]> BoundMembers = new();

        private static string? BoundRows(TypeReference owner)
        {
            if (owner is TypeSpecification or GenericParameter || !PackageAssemblies.IsFramework(PackageAssemblies.Scope(owner)))
            {
                return null;
            }

            if (owner.FullName == "System.Enum" && ScalarPlatformType(owner))
            {
                return "in- GetValue cSystem.Object";
            }
            if (owner.FullName == "System.ValueType" && ScalarPlatformType(owner))
            {
                return "i-v Equals vSystem.Boolean -cSystem.Object obj\ni-v GetHashCode vSystem.Int32\ni-v ToString cSystem.String\nif- .ctor vSystem.Void";
            }
            if (owner.MetadataType == MetadataType.Object)
            {
                return "i-- GetType cSystem.Type\nif- MemberwiseClone cSystem.Object\nifv Finalize vSystem.Void\ni-v ToString cSystem.String\n" +
                    "i-v Equals vSystem.Boolean -cSystem.Object obj\ns-- Equals vSystem.Boolean -cSystem.Object objA -cSystem.Object objB\n" +
                    "s-- ReferenceEquals vSystem.Boolean -cSystem.Object objA -cSystem.Object objB\ni-v GetHashCode vSystem.Int32\ni-- .ctor vSystem.Void";
            }

            if (owner.FullName is "System.Diagnostics.Debugger" or "System.Diagnostics.Stopwatch")
            {
                var scope = PackageAssemblies.Scope(owner);
                if (!ScalarPlatformType(owner) && scope.Name is not ("System.Diagnostics.Debug" or "System.Diagnostics.Tools"))
                {
                    return null;
                }

                return owner.FullName == "System.Diagnostics.Debugger" ?
                                    "sp- get_IsAttached vSystem.Boolean\ns-- IsLogging vSystem.Boolean\ns-- Log vSystem.Void -vSystem.Int32 level -cSystem.String category -cSystem.String message" :
                                    "i-- .ctor vSystem.Void\ns-- StartNew cSystem.Diagnostics.Stopwatch\ns-- GetTimestamp vSystem.Int64\n" +
                                    "s-- GetElapsedTime vSystem.TimeSpan -vSystem.Int64 startingTimestamp\ns-- GetElapsedTime vSystem.TimeSpan -vSystem.Int64 startingTimestamp -vSystem.Int64 endingTimestamp\n" +
                                    "i-- Start vSystem.Void\ni-- Stop vSystem.Void\ni-- Restart vSystem.Void\ni-- Reset vSystem.Void\n" +
                                    "ip- get_Elapsed vSystem.TimeSpan\nip- get_ElapsedTicks vSystem.Int64\nip- get_ElapsedMilliseconds vSystem.Int64\nip- get_IsRunning vSystem.Boolean";
            }
            return ScalarPlatformType(owner) ? GeneratedMemberRows(owner.FullName) : null;
        }

        private static bool TryBoundLookup(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is BoundProperty bound)
            {
                return BoundPropertyOperation(vm, site, bound, args, out result);
            }

            if (target is not BclType descriptor || site.DeclaringType.FullName != "System.Type" || site.Name is not
                            ("GetMethods" or "GetMethod" or "GetConstructor" or "GetConstructors" or "GetProperty" or "GetProperties" or "GetMembers"))
            {
                return false;
            }

            var owner = descriptor.Metadata;
            if (FrameworkTypeDefinition(owner) != null)
            {
                return false;
            }
            // These two core types expose their complete portable instance member surface here.
            // Other bound tables describe selected callable methods, without their fields or nested types.
            if (site.Name == "GetMembers" && owner.FullName is not ("System.Object" or "System.ValueType"))
            {
                return false;
            }
            var rows = BoundRows(owner);
            if (rows == null)
            {
                return false;
            }

            var query = MemberLookup.From(site, args);
            if (query == null)
            {
                return false;
            }

            var candidates = BoundMembers.GetValue(owner, type => ReadBoundMethods(type, rows));
            bool all = site.Name == "GetMembers" && site.HasThis && ValidScalarSignature(site) && site.FullName is
                "System.Reflection.MemberInfo[] System.Type::GetMembers()" or
                "System.Reflection.MemberInfo[] System.Type::GetMembers(System.Reflection.BindingFlags)";
            if (site.Name == "GetMembers" && !all)
            {
                return false;
            }
            // ValueType overrides Object's instance equality, hashing and formatting slots.
            // Expose inherited, callable Object members according to the same BindingFlags.
            if (owner.FullName == "System.ValueType" && !query.Flags.HasFlag(BindingFlags.DeclaredOnly))
            {
                var root = owner.Module.TypeSystem.Object;
                var inherited = BoundMembers.GetValue(root, type => ReadBoundMethods(type, BoundRows(type)!))
                    .Where(m => !m.IsConstructor && (!m.Site.HasThis || m.Site.Name is not ("Equals" or "GetHashCode" or "ToString")))
                    .Select(m => m with { Reflected = owner });
                candidates = [.. candidates, .. inherited];
            }
            bool property = site.Name is "GetProperty" or "GetProperties";
            bool constructors = site.Name is "GetConstructor" or "GetConstructors";
            var matches = new List<object>();
            foreach (var candidate in candidates)
            {
                vm.Tick();
                var method = candidate.Site;
                if (query.GenericArity is > 0 || !all && constructors != candidate.IsConstructor || property && !candidate.IsGetter)
                {
                    continue;
                }

                var name = property ? method.Name[4..] : method.Name;
                if (!query.Accept(name, candidate.IsPublic, !candidate.IsPublic && !candidate.IsFamily, !method.HasThis,
                    candidate.Site.DeclaringType != candidate.Reflected))
                {
                    continue;
                }

                if (property ? !query.AcceptProperty(method.Parameters.Count) :
                    !query.AcceptParameters(vm, method, GenericContext.Empty))
                {
                    continue;
                }

                matches.Add(property ? new BoundProperty(candidate) : candidate);
            }
            if (all)
            {
                var methods = matches.Cast<MappedMethod>().ToArray();
                matches.Clear();
                matches.AddRange(methods.Where(m => !m.IsConstructor));
                matches.AddRange(methods.Where(m => m.IsConstructor));
                matches.AddRange(methods.Where(m => m.IsGetter).Select(m => new BoundProperty(m)));
            }
            if (all || site.Name is "GetMethods" or "GetConstructors" or "GetProperties")
            {
                var array = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, matches.Count);
                for (int i = 0; i < matches.Count; i++)
                {
                    array.SetValue(matches[i], i);
                }

                result = array;
            }
            else if (query.HasSignature)
            {
                result = SelectLookupMember(vm, site, query, matches);
            }
            else
            {
                result = SingleLookupMember(query, matches);
            }

            return true;
        }

        private static MappedMethod[] ReadBoundMethods(TypeReference owner, string rows)
        {
            var types = new Dictionary<string, TypeReference>(StringComparer.Ordinal);
            var module = owner.Module;
            TypeReference Decode(string token)
            {
                if (types.TryGetValue(token, out var cached))
                {
                    return cached;
                }

                TypeReference type;
                if (token.EndsWith("[]", StringComparison.Ordinal))
                {
                    type = new ArrayType(Decode(token[..^2]));
                }
                else
                {
                    var name = token[1..];
                    int dot = name.LastIndexOf('.');
                    type = name == owner.FullName ? owner : NamedPlatformType(module, name, false) ??
                        (token[0] == 'e' ? new BoundValueType(name[..dot], name[(dot + 1)..], module)
                            : new TypeReference(name[..dot], name[(dot + 1)..], module, module.TypeSystem.CoreLibrary, token[0] == 'v'));
                }
                types.Add(token, type);
                return type;
            }
            var methods = new List<MappedMethod>();
            foreach (var row in rows.Split('\n'))
            {
                var columns = row.Split(' ');
                var flags = columns[0];
                var method = new MethodReference(columns[1], Decode(columns[2]), owner) { HasThis = flags[0] == 'i' };
                for (int i = 3; i < columns.Length; i += 2)
                {
                    var parameter = columns[i];
                    var type = Decode(parameter[1..]);
                    var byRef = parameter[0] is 'o' or 'r';
                    var named = columns[i + 1];
                    var split = named.IndexOf('=');
                    var definition = new ParameterDefinition(split < 0 ? named : named[..split],
                        parameter[0] == 'o' ? Mono.Cecil.ParameterAttributes.Out : Mono.Cecil.ParameterAttributes.None,
                        byRef ? new ByReferenceType(type) : type);
                    if (split >= 0)
                    {
                        definition.IsOptional = true;
                        var encoded = named[(split + 1)..];
                        if (encoded != "?")
                        {
                            definition.Constant = DecodeDefault(type, encoded);
                            definition.HasDefault = true;
                        }
                    }
                    method.Parameters.Add(definition);
                }
                methods.Add(new MappedMethod(method, owner, flags[1] == 'p', flags[2] == 'v', flags[1] is not ('n' or 'f'), flags[1] == 'f'));
            }
            return methods.ToArray();
        }

        private static object? DecodeDefault(TypeReference type, string encoded)
        {
            var value = encoded[1..];
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            return encoded[0] switch
            {
                'n' => null,
                's' => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value)),
                'c' => (char)int.Parse(value, culture),
                't' => true,
                'f' => false,
                _ => type.MetadataType switch
                {
                    MetadataType.SByte => sbyte.Parse(value, culture),
                    MetadataType.Byte => byte.Parse(value, culture),
                    MetadataType.Int16 => short.Parse(value, culture),
                    MetadataType.UInt16 => ushort.Parse(value, culture),
                    MetadataType.UInt32 => uint.Parse(value, culture),
                    MetadataType.Int64 => long.Parse(value, culture),
                    MetadataType.UInt64 => ulong.Parse(value, culture),
                    MetadataType.Single => float.Parse(value, culture),
                    MetadataType.Double => double.Parse(value, culture),
                    _ when type.FullName == "System.Decimal" => decimal.Parse(value, culture),
                    _ => int.Parse(value, culture)
                }
            };
        }

        private static bool BoundPropertyOperation(ManagedVm vm, MethodReference site, BoundProperty property,
            object?[] args, out object? result)
        {
            result = null;
            var getter = property.Getter;
            var signature = getter.Site;
            if (site.DeclaringType.FullName is not ("System.Reflection.PropertyInfo" or "System.Reflection.MemberInfo"))
            {
                return false;
            }

            switch (site.Name)
            {
                case "get_Name": result = signature.Name[4..]; return true;
                case "get_DeclaringType": result = new BclType(signature.DeclaringType); return true;
                case "get_ReflectedType": result = new BclType(getter.Reflected); return true;
                case "get_PropertyType": result = new BclType(signature.ReturnType); return true;
                case "get_CanRead": result = true; return true;
                case "get_CanWrite": result = false; return true;
                case "get_GetMethod" or "GetGetMethod": result = getter; return true;
                case "get_SetMethod" or "GetSetMethod": return true;
                case "SetValue": throw new ArgumentException("This property has no mapped setter.");
                case "GetAccessors":
                    var methods = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, 1);
                    methods.SetValue(getter, 0);
                    result = methods; return true;
                case "GetIndexParameters":
                    var parameters = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, signature.Parameters.Count);
                    for (int i = 0; i < parameters.Length; ++i)
                    {
                        parameters.SetValue(new MappedParameter(getter, i), i);
                    }

                    result = parameters; return true;
                case "GetValue" when args is [_] or [_, null or object[]] or [_, int, _, null or object[], null or System.Globalization.CultureInfo]:
                    var values = args.Length switch { 2 => (object?[]?)args[1] ?? [], 5 => (object?[]?)args[3] ?? [], _ => [] };
                    if (values.Length != signature.Parameters.Count)
                    {
                        throw new TargetParameterCountException();
                    }

                    CheckTarget(vm, !signature.HasThis, args[0], signature.DeclaringType);
                    result = InvokeReflected(vm, null, signature, signature.DeclaringType, null, args[0], values,
                        mappedVirtual: getter.IsVirtual, invocation: args.Length == 5 ? InvocationOptions(args, 1, passCulture: false) : default);
                    return true;
                default: return false;
            }
        }
    }
}
