using Mono.Cecil;
using AssemblyName = System.Reflection.AssemblyName;
using ParsedName = System.Reflection.Metadata.TypeName;

namespace ManagedILInterpreter
{
    internal sealed class GuestDomain
    {
        internal Dictionary<string, object?> Slots { get; } = new(StringComparer.Ordinal);
        internal GuestDomainSetup Setup { get; } = new();
        // Notifications belong to this mod and fire once per newly admitted stream image.
        internal object? AssemblyLoadHandlers;
    }

    internal sealed class GuestDomainSetup;

    internal partial class ManagedVm
    {
        internal GuestDomain Domain { get; } = new();
    }

    internal static partial class ManagedBcl
    {
        private sealed record GuestAssemblyLoadArgs(GuestAssembly Loaded);
        private enum TypeLookupScope { Caller, Assembly, Module, EmitModuleBuilder }
        private sealed record TypeNameResolvers(BclDelegate? Assembly, BclDelegate? Type);

        internal static bool IsDomainApi(MethodReference method) => (method.DeclaringType.FullName, method.Name, method.HasThis) switch
        {
            ("System.Type", "GetType", false) => IsTypeNameLookup(method),
            ("System.AppDomain", "get_CurrentDomain", false) => IsGuestCurrentDomainGetter(method),
            ("System.AppDomain", "get_SetupInformation", true) => method.Parameters.Count == 0,
            ("System.AppDomain", "get_IsFullyTrusted", true) => IsGuestDomainTrustGetter(method),
            ("System.AppDomain", "GetAssemblies", true) => method.Parameters.Count == 0,
            ("System.AppDomain", "add_AssemblyLoad" or "remove_AssemblyLoad", true) => ValidScalarSignature(method) &&
                method.ReturnType.MetadataType == MetadataType.Void && method.Parameters is [{ ParameterType.FullName: "System.AssemblyLoadEventHandler" }],
            ("System.AppDomain", "add_AssemblyResolve" or "remove_AssemblyResolve", true) => ValidScalarSignature(method) &&
                CapabilityType(method.ReturnType, "System.Void") && method.Parameters is [{ ParameterType: var resolver }] &&
                CapabilityType(resolver, "System.ResolveEventHandler"),
            ("System.AppDomain", "Load", true) => method.Parameters is [{ ParameterType.FullName: "System.String" or "System.Reflection.AssemblyName" }],
            ("System.AppDomain", "GetData", true) => method.Parameters is [{ ParameterType.FullName: "System.String" }],
            ("System.AppDomain", "SetData", true) => method.Parameters is
                [{ ParameterType.FullName: "System.String" }, { ParameterType.FullName: "System.Object" }],
            _ => false
        };

        internal static bool IsGuestCurrentDomainGetter(MethodReference method) => !method.HasThis && ValidScalarSignature(method) &&
            method.FullName == "System.AppDomain System.AppDomain::get_CurrentDomain()";

        internal static bool IsGuestDomainTrustGetter(MethodReference method) => method.HasThis && ValidScalarSignature(method) &&
            method.FullName == "System.Boolean System.AppDomain::get_IsFullyTrusted()";

        private static bool TryDomainApi(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is BclType descriptor && site.DeclaringType.FullName == "System.Type" && site.Name == "get_AssemblyQualifiedName")
            {
                result = QualifiedTypeName(vm, descriptor.Metadata);
                return true;
            }
            if (target is GuestAssemblyLoadArgs loaded && site.HasThis && site.Parameters.Count == 0 &&
                site.FullName == "System.Reflection.Assembly System.AssemblyLoadEventArgs::get_LoadedAssembly()")
            {
                result = loaded.Loaded;
                return true;
            }
            if (!IsDomainApi(site))
            {
                return false;
            }

            if (site.DeclaringType.FullName == "System.Type")
            {
                var name = args[0] as string ?? throw new ArgumentNullException("typeName");
                var resolvers = site.Parameters.Count >= 3 && site.Parameters[1].ParameterType is GenericInstanceType
                    ? new TypeNameResolvers((BclDelegate?)args[1], (BclDelegate?)args[2]) : null;
                int options = resolvers == null ? 1 : 3;
                var throws = args.Length > options && args[options] is true;
                var ignore = args.Length > options + 1 && args[options + 1] is true;
                if (name.Length > 16384)
                {
                    throw new VmLimitException("Reflected type name exceeds the mod size limit.");
                }

                var caller = IlMachine.CurrentModule(vm, false);
                ParsedName? parsed = null;
                if (name.Length != 0 && throws) parsed = ParsedName.Parse(name, new() { MaxNodes = 128 });
                else ParsedName.TryParse(name, out parsed, new() { MaxNodes = 128 });
                result = parsed == null ? MissingNamedType(vm, name, throws) :
                    ResolvePackageTypeName(vm, caller, parsed, ignore, throws, resolvers: resolvers);

                return true;
            }
            if (site.Name == "get_CurrentDomain") { result = vm.Domain; return true; }
            if (!ReferenceEquals(target, vm.Domain))
            {
                return false;
            }

            switch (site.Name)
            {
                case "get_IsFullyTrusted": result = false; return true;
                case "add_AssemblyResolve" or "remove_AssemblyResolve":
                    throw new System.Security.SecurityException("A mod cannot register a process-wide assembly resolver.");
                case "add_AssemblyLoad":
                case "remove_AssemblyLoad":
                    if (args[0] != null && (args[0] is not BclDelegate handler || !Matches(handler.Type, site.Parameters[0].ParameterType)))
                    {
                        throw new InvalidCastException("Expected a guest AssemblyLoadEventHandler.");
                    }

                    vm.Domain.AssemblyLoadHandlers = MergeDelegates(vm, (BclDelegate?)vm.Domain.AssemblyLoadHandlers,
                                            (BclDelegate?)args[0], site.Name == "add_AssemblyLoad");
                    return true;
                case "get_SetupInformation": result = vm.Domain.Setup; return true;
                case "GetAssemblies":
                    var assemblies = vm.AllGuestAssemblies();
                    var array = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, assemblies.Length);
                    var index = 0;
                    foreach (var assembly in assemblies)
                    {
                        array.SetValue(ReflectAssembly(assembly), index++);
                    }

                    result = array; return true;
                case "Load":
                    var id = args[0] switch
                    {
                        string display => new AssemblyName(display),
                        AssemblyName identity => identity,
                        _ => throw new ArgumentNullException("assemblyRef")
                    };
                    var requester = IlMachine.CurrentAssembly(vm, false);
                    result = ReflectAssembly(vm.Assemblies.ByDisplayName(id, vm.Profile.MonoCompatibility, requester) ??
                        vm.Assemblies.ResolveStreamName(id, requester) ??
                        throw new FileNotFoundException(id.FullName));
                    return true;
                case "GetData":
                    vm.Domain.Slots.TryGetValue((string?)args[0] ?? throw new ArgumentNullException("name"), out result);
                    return true;
                case "SetData":
                    var key = (string?)args[0] ?? throw new ArgumentNullException("name");
                    if (args[1] == null)
                    {
                        vm.Domain.Slots.Remove(key);
                    }
                    else
                    {
                        if (!vm.Domain.Slots.ContainsKey(key))
                        {
                            CheckLength(vm.Domain.Slots.Count + 1);
                        }

                        vm.Domain.Slots[key] = args[1];
                    }
                    return true;
                default: return false;
            }
        }

        private static bool IsTypeNameLookup(MethodReference method)
        {
            var parameters = method.Parameters;
            if (!ValidScalarSignature(method) || !CapabilityType(method.ReturnType, "System.Type") ||
                parameters.Count is < 1 or > 5 || !CapabilityType(parameters[0].ParameterType, "System.String")) return false;
            int options = 1;
            if (parameters.Count >= 3 && parameters[1].ParameterType is GenericInstanceType load)
            {
                if (!CapabilityType(load.ElementType, "System.Func`2") || load.GenericArguments is not [var id, var assembly] ||
                    !CapabilityType(id, "System.Reflection.AssemblyName") || !CapabilityType(assembly, "System.Reflection.Assembly") ||
                    parameters[2].ParameterType is not GenericInstanceType find || !CapabilityType(find.ElementType, "System.Func`4") ||
                    find.GenericArguments is not [var source, var name, var ignore, var type] || !Matches(source, assembly) ||
                    !CapabilityType(name, "System.String") || !CapabilityType(ignore, "System.Boolean") || !CapabilityType(type, "System.Type")) return false;
                options = 3;
            }
            return parameters.Count <= options + 2 && parameters.Skip(options).All(p => CapabilityType(p.ParameterType, "System.Boolean"));
        }

        private static object? ResolvePackageTypeName(ManagedVm vm, ModuleDefinition caller, ParsedName name,
            bool ignoreCase, bool throws, AssemblyName? enclosing = null, TypeLookupScope lookupScope = TypeLookupScope.Caller,
            TypeNameResolvers? resolvers = null)
        {
            vm.Tick();
            var scope = name.AssemblyName?.ToAssemblyName() ?? enclosing;
            if (name.IsArray || name.IsByRef || name.IsPointer)
            {
                var element = ResolvePackageTypeName(vm, caller, name.GetElementType(), ignoreCase, throws, scope, lookupScope, resolvers);
                if (element == null) return null;
                string member = name.IsByRef ? "MakeByRefType" : name.IsPointer ? "MakePointerType" : "MakeArrayType";
                return CallFrameworkVirtual(vm, "System.Type", element, member, name.IsArray && !name.IsSZArray ? [name.GetArrayRank()] : []);
            }
            if (name.IsConstructedGenericType)
            {
                var template = ResolvePackageTypeName(vm, caller, name.GetGenericTypeDefinition(), ignoreCase, throws, scope, lookupScope, resolvers);
                if (template == null)
                {
                    return null;
                }

                var arguments = name.GetGenericArguments();
                var types = vm.NewArray(Catalog.Value.Find("System.Private.CoreLib", "System.Type")!, GenericContext.Empty, arguments.Length);
                for (int i = 0; i < arguments.Length; i++)
                {
                    var arg = ResolvePackageTypeName(vm, caller, arguments[i], ignoreCase, throws, lookupScope: lookupScope, resolvers: resolvers);
                    if (arg == null) return null;
                    types.SetValue(arg, i);
                }
                return CallFrameworkVirtual(vm, "System.Type", template, "MakeGenericType", [types]);
            }
            if (resolvers != null) return ResolveWithCallbacks(vm, caller, name, scope, resolvers, ignoreCase, throws);
            var type = ResolveNamedPackageType(vm, caller, MetadataName(name), scope, lookupScope, ignoreCase, throws);
            return ReflectNamedPackageType(vm, name, type, throws, lookupScope);
        }

        private static object? ReflectNamedPackageType(ManagedVm vm, ParsedName name, TypeReference? type, bool throws, TypeLookupScope lookupScope)
        {
            if (type == null) return MissingNamedType(vm, name.FullName, throws);
            if (type is TypeDefinition definition && OpenEmitBuilder(definition) is { } builder)
            {
                return lookupScope == TypeLookupScope.EmitModuleBuilder ? builder : MissingNamedType(vm, name.FullName, throws);
            }
            return InternType(vm, new BclType(type));
        }

        private static object? MissingNamedType(ManagedVm vm, string name, bool throws)
        {
            if (!throws) return null;
            var error = new TypeLoadException($"Could not load type '{name}'.");
            vm.MissingTypeNames.Add(error, name);
            throw error;
        }

        private static FileNotFoundException MissingNamedAssembly(AssemblyName scope)
        {
            var display = new AssemblyName(scope.FullName);
            display.CultureName ??= "";
            if (display.GetPublicKeyToken() == null) display.SetPublicKeyToken([]);
            return new FileNotFoundException($"Could not load file or assembly '{display.FullName}'.", display.FullName);
        }

        private static object? CallFrameworkVirtual(ManagedVm vm, string owner, object receiver, string name, object?[] args)
        {
            var method = Catalog.Value.Find("System.Private.CoreLib", owner)!.Methods.Single(m =>
                !m.IsStatic && m.Name == name && m.Parameters.Count == args.Length);
            return vm.Call(method, GenericContext.Empty, receiver, args, true);
        }

        private static object? ResolveWithCallbacks(ManagedVm vm, ModuleDefinition caller, ParsedName name, AssemblyName? scope,
            TypeNameResolvers resolvers, bool ignoreCase, bool throws)
        {
            if (scope == null && resolvers.Type == null)
            {
                var found = ResolveNamedPackageType(vm, caller, MetadataName(name), null, TypeLookupScope.Caller, ignoreCase, throws);
                return ReflectNamedPackageType(vm, name, found, throws, TypeLookupScope.Caller);
            }
            object? assembly = null;
            if (scope != null)
            {
                assembly = resolvers.Assembly != null ? InvokeDelegate(vm, resolvers.Assembly, [scope]) :
                    ReflectionImage(vm, scope, caller.Assembly) is { } image ? ReflectModuleAssembly(image.MainModule) : null;
                if (assembly == null)
                {
                    if (throws) throw resolvers.Assembly == null ? MissingNamedAssembly(scope) :
                        new FileNotFoundException($"The assembly resolver could not find '{scope.FullName}'.");
                    return null;
                }
            }

            var outer = name;
            var nested = new Stack<string>();
            while (outer.IsNested)
            {
                nested.Push(ParsedName.Unescape(outer.Name));
                outer = outer.DeclaringType;
            }
            object? type;
            if (resolvers.Type != null)
            {
                type = InvokeDelegate(vm, resolvers.Type, [assembly, outer.FullName, ignoreCase]);
                if (type == null) return MissingNamedType(vm, outer.FullName, throws);
            }
            else type = CallFrameworkVirtual(vm, "System.Reflection.Assembly", assembly!, "GetType", [outer.FullName, throws, ignoreCase]);

            if (type == null) return null;
            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            if (ignoreCase) flags |= System.Reflection.BindingFlags.IgnoreCase;
            foreach (var child in nested)
            {
                type = CallFrameworkVirtual(vm, "System.Type", type, "GetNestedType", [child, (int)flags]);
                if (type == null) return MissingNamedType(vm, name.FullName, throws);
            }
            return type;
        }

        private static TypeReference? ResolveNamedPackageType(ManagedVm vm, ModuleDefinition caller, string path, AssemblyName? scope,
            TypeLookupScope lookupScope, bool ignoreCase, bool throws)
        {
            if (lookupScope is TypeLookupScope.Module or TypeLookupScope.EmitModuleBuilder && scope == null)
                return LookupImageType(vm, caller, path, ignoreCase, moduleOnly: true);
            var assembly = scope == null ? caller.Assembly : ReflectionImage(vm, scope, caller.Assembly);
            if (assembly != null)
            {
                var type = LookupAssemblyType(vm, assembly, path, ignoreCase);
                if (type != null || scope != null || lookupScope == TypeLookupScope.Assembly) return type;
            }
            if (scope != null && !KnownPlatformAssembly(caller, scope))
            {
                if (throws)
                {
                    throw MissingNamedAssembly(scope);
                }

                return null;
            }
            if (scope == null && FrameworkTypeDefinition(caller.TypeSystem.Object)?.Module.Assembly is { } core &&
                LookupAssemblyType(vm, core, path, ignoreCase) is { } systemType) return systemType;
            if (string.Equals(path, BigIntegerName, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                // This type is outside CoreLib. Caller and assembly-qualified lookups
                // must find its declaration or a real forwarder in the selected image.
                return null;
            }
            var platform = NamedPlatformType(caller, path, ignoreCase);
            if (platform != null && scope != null)
            {
                var collections = platform.FullName is "System.Collections.Generic.List`1" or "System.Collections.Generic.Dictionary`2"
                    or "System.Collections.Generic.HashSet`1";
                if (scope.Name!.Equals("System.Collections", StringComparison.OrdinalIgnoreCase) && !collections
                    || scope.Name.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase) && collections)
                {
                    return null;
                }
            }
            return platform;
        }

        private static string MetadataName(ParsedName name) => name.IsNested
            ? MetadataName(name.DeclaringType) + "/" + ParsedName.Unescape(name.Name) : ParsedName.Unescape(name.FullName);

        private static readonly AssemblyName CoreIdentity = typeof(object).Assembly.GetName();
        private static readonly HashSet<string> PlatformIdentities = new(StringComparer.OrdinalIgnoreCase)
            { "System.Private.CoreLib", "mscorlib", "System.Runtime", "netstandard", "System.Collections" };

        private static bool KnownPlatformAssembly(ModuleDefinition module, AssemblyName requested)
        {
            if (requested.Name == null || !PlatformIdentities.Contains(requested.Name))
            {
                return false;
            }

            var core = string.Equals(requested.Name, CoreIdentity.Name, StringComparison.OrdinalIgnoreCase);
            var mapped = module.AssemblyReferences.FirstOrDefault(r => string.Equals(r.Name, requested.Name, StringComparison.OrdinalIgnoreCase)
                && PackageAssemblies.IsFramework(r));
            if (!core && mapped == null)
            {
                return false;
            }

            var version = core ? CoreIdentity.Version : mapped!.Version;
            var token = core ? CoreIdentity.GetPublicKeyToken() : mapped!.PublicKeyToken;
            return (requested.Version == null || requested.Version == version)
                && string.IsNullOrEmpty(requested.CultureName)
                && (requested.GetPublicKeyToken() is not { } supplied || supplied.AsSpan().SequenceEqual(token));
        }

        private static readonly string[] PlatformNames = [
            "System.Object", "System.String", "System.Boolean", "System.Char", "System.SByte", "System.Byte", "System.Int16",
            "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
            "System.IntPtr", "System.UIntPtr", "System.Void", "System.Guid", "System.Decimal", "System.TimeSpan", "System.DateTime", "System.DateTimeOffset",
            "System.Half", "System.Int128", "System.UInt128",
            "System.Array", "System.ValueType", "System.Enum", "System.Attribute", "System.Type", "System.AppDomain", "System.Exception",
            "System.IDisposable", "System.IComparable", "System.IComparable`1", "System.IEquatable`1", "System.Nullable`1",
            "System.Collections.Generic.List`1", "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.HashSet`1",
            "System.Collections.Generic.IEnumerable`1", "System.Collections.Generic.IEnumerator`1", "System.Collections.Generic.IList`1",
            "System.Collections.Generic.ICollection`1", "System.Collections.Generic.IReadOnlyList`1", "System.Collections.Generic.IReadOnlyCollection`1"
        ];

        private static TypeReference? NamedPlatformType(ModuleDefinition module, string path, bool ignoreCase)
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(path, BigIntegerName, comparison))
            {
                return BigIntegerType;
            }
            var name = Array.Find(PlatformNames, n => string.Equals(n, path, comparison));
            var ts = module.TypeSystem;
            if (name == null)
            {
                foreach (var owner in GeneratedOwners)
                {
                    if (!string.Equals(owner.Name, path, comparison))
                    {
                        continue;
                    }

                    var separator = owner.Name.LastIndexOf('.');
                    return new TypeReference(owner.Name[..separator], owner.Name[(separator + 1)..], module, ts.CoreLibrary, owner.ValueType);
                }
                return null;
            }
            TypeReference? primitive = name switch
            {
                "System.Object" => ts.Object,
                "System.String" => ts.String,
                "System.Boolean" => ts.Boolean,
                "System.Char" => ts.Char,
                "System.SByte" => ts.SByte,
                "System.Byte" => ts.Byte,
                "System.Int16" => ts.Int16,
                "System.UInt16" => ts.UInt16,
                "System.Int32" => ts.Int32,
                "System.UInt32" => ts.UInt32,
                "System.Int64" => ts.Int64,
                "System.UInt64" => ts.UInt64,
                "System.Single" => ts.Single,
                "System.Double" => ts.Double,
                "System.IntPtr" => ts.IntPtr,
                "System.UIntPtr" => ts.UIntPtr,
                "System.Void" => ts.Void,
                _ => null
            };
            if (primitive != null)
            {
                return primitive;
            }

            int dot = name.LastIndexOf('.');
            var type = new TypeReference(name[..dot], name[(dot + 1)..], module, ts.CoreLibrary,
                name is "System.Guid" or "System.Decimal" or "System.DateTime" or "System.DateTimeOffset" or "System.TimeSpan" or
                    "System.Half" or "System.Int128" or "System.UInt128" or "System.Nullable`1");
            int arity = name.EndsWith("`1", StringComparison.Ordinal) ? 1 : name.EndsWith("`2", StringComparison.Ordinal) ? 2 : 0;
            for (int i = 0; i < arity; i++)
            {
                type.GenericParameters.Add(new GenericParameter("T" + i, type));
            }

            return type;
        }

        private static string? QualifiedTypeName(ManagedVm vm, TypeReference type, bool includeAssembly = true)
        {
            var root = type;
            while (root is ArrayType or PointerType or ByReferenceType)
            {
                root = ((TypeSpecification)root).ElementType;
            }
            if (root is GenericParameter or FunctionPointerType || root is GenericInstanceType && IsOpen(vm, root))
            {
                return null;
            }

            string Name(TypeReference t) => t switch
            {
                GenericInstanceType g => Name(g.ElementType) + "[" + string.Join(",", g.GenericArguments.Select(a => "[" + QualifiedTypeName(vm, a) + "]")) + "]",
                ArrayType a => Name(a.ElementType) + (a.IsVector ? "[]" : a.Rank == 1 ? "[*]" : "[" + new string(',', a.Rank - 1) + "]"),
                ByReferenceType a => Name(a.ElementType) + "&",
                PointerType a => Name(a.ElementType) + "*",
                _ => t.DeclaringType != null ? Name(t.DeclaringType) + "+" + Escape(t.Name) :
                    (string.IsNullOrEmpty(t.Namespace) ? "" : Escape(t.Namespace) + ".") + Escape(t.Name)
            };
            static string Escape(string s) => s.Replace("\\", "\\\\").Replace("+", "\\+").Replace(",", "\\,")
                .Replace("[", "\\[").Replace("]", "\\]").Replace("&", "\\&").Replace("*", "\\*");
            if (!includeAssembly)
            {
                return Name(type);
            }

            var identity = PackageAssemblies.Scope(type);
            string assembly = ReflectedTypeModule(vm, type.Module, type)?.Assembly.Name.FullName ??
                (PackageAssemblies.IsFramework(identity) ? CoreIdentity.FullName : identity.FullName);
            return Name(type) + ", " + assembly;
        }
    }
}
