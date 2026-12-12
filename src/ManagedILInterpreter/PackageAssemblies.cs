using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mono.Cecil;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;
using MethodDefinition = Mono.Cecil.MethodDefinition;
using ModuleReference = Mono.Cecil.ModuleReference;
using TypeDefinition = Mono.Cecil.TypeDefinition;
using TypeReference = Mono.Cecil.TypeReference;

namespace ManagedILInterpreter
{

    /// <summary>Cecil never probes the GAC, the application directory or the file system.</summary>
    internal sealed partial class PackageAssemblies : IAssemblyResolver
    {
        private static bool PlatformKey(byte[]? token) =>
            token is [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a];
        private const string ExpressionLibraryName = "System.Linq.Expressions";
        private readonly System.Reflection.AssemblyName? hostContract;
        private static readonly Version UnspecifiedVersion = new(0, 0, 0, 0);
        // Original Windows x64 runtime images for .NET 8.0.34 and .NET 10.0.15.
        private static readonly Dictionary<string, byte[]> FrameworkLibraryHashes = new(StringComparer.Ordinal)
        {
            ["System.Linq.Expressions, Version=8.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"] =
                PortableHostHex.FromHexString("F7E56E569AFD44AE435A326908C4BD2F6D12462979CBFF50E2EAEA4CE53FECCD"),
            ["System.Linq.Expressions, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"] =
                PortableHostHex.FromHexString("A4FCBD909BB6FDD8A058C06F23BD149A9DFB0B9462C2F757DBBC1DA9DFD583E4"),
            ["Microsoft.CSharp, Version=8.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"] =
                PortableHostHex.FromHexString("6447482369DD392E2DCD615422C058EF3E82561C4F9027B84AF3B530F492BE4F"),
            ["Microsoft.CSharp, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"] =
                PortableHostHex.FromHexString("B48D497A3EC9EF5CF7FD1EEAF01E6F77673D8852C9C04A25B3B513B09E1F1C0B")
        };
        private readonly Dictionary<string, AssemblyDefinition> assemblies = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Assembly, string Name), TypeDefinition> types = [];
        private readonly Dictionary<(string Assembly, string Name), AssemblyNameReference> forwarders = [];
        private readonly Dictionary<TypeReference, TypeReference> canonicalTypes = new(PortableIdentityComparer.Instance);
        private readonly List<Stream> streams = [];
        private readonly Dictionary<Mono.Cecil.ModuleDefinition, (ReadOnlyMemory<byte> Data, string Path)> images = [];

        // Session caches may hold these modules strongly. Exclude emitted metadata,
        // stream-loaded assemblies and modules owned by a collectible child scope.
        internal bool IsFixedImage(Mono.Cecil.ModuleDefinition? module) =>
            module != null && images.ContainsKey(module) && !streamModules.Contains(module) && !IsEmitModule(module);

        public AssemblyDefinition Open(IlPackage package, IReadOnlyList<IlPackage> libraries)
            => Open(package, libraries, null);

        internal AssemblyDefinition Open(IlPackage package, IReadOnlyList<IlPackage> libraries, IlCompatibilityReport? report)
        {
            foreach (var library in libraries)
            {
                AddPackage(library, gameLibrary: true);
            }

            var entry = AddPackage(package, gameLibrary: false) ?? throw new InvalidDataException("A .NET mod must select an entry DLL.");
            foreach (var loaded in Loaded)
            {
                foreach (var reference in loaded.Modules.SelectMany(module => module.AssemblyReferences))
                {
                    if (assemblies.ContainsKey(reference.Name) || (!IsFramework(reference) && !IsHostContract(reference)))
                    {
                        if (report == null)
                        {
                            Resolve(reference, loaded);
                            continue;
                        }
                        var candidate = FindBinding(reference.Name)?.Assembly;
                        try
                        {
                            candidate = Resolve(reference, loaded);
                            report.AddDependency(loaded, reference, candidate, PackagePath(candidate.MainModule));
                        }
                        catch (VmFaultException error)
                        {
                            report.AddDependency(loaded, reference, candidate, candidate == null ? null : PackagePath(candidate.MainModule));
                            report.AddIssue(loaded.Name.FullName, error.Message);
                        }
                    }
                }
            }
            return entry;

        }

        private AssemblyDefinition? AddPackage(IlPackage source, bool gameLibrary, IAssemblyResolver? resolver = null)
        {
            AssemblyDefinition? entry = null;
            var moduleDlls = new HashSet<string>(StringComparer.Ordinal);
            var linkedPaths = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string>? bundledFrameworkNames = null;
            foreach (var path in source.Paths.Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                var data = source.ReadBytes(path);
                using var pe = new PEReader(OpenImageStream(data));
                // Verified framework images can supply managed IL as package dependencies.
                var bundled = !gameLibrary && path != source.EntryPoint ? BundledFrameworkImage(pe, data, path) : null;
                if (bundled is { Name: var bundledName } && !(bundledFrameworkNames ??= new(StringComparer.OrdinalIgnoreCase)).Add(bundledName))
                    throw new InvalidDataException($"Duplicate bundled framework library '{bundledName}' in '{path}'.");
                var metadata = ManagedMetadata(pe, path, gameLibrary || bundled != null);
                if (!metadata.IsAssembly)
                {
                    moduleDlls.Add(path);
                    continue;
                }
                var assembly = ReadModuleImage(data, resolver ?? this).Assembly;
                // DLLs which impersonate an SDK or platform library may never provide guest method bodies.
                var name = assembly.Name.Name;
                bool satellite = path != source.EntryPoint && IsResourceSatellite(metadata, path);
                if (bundled is { Hash: var hash } && assemblies.TryGetValue(name, out var existing) && HasImageSha256(existing.MainModule, hash))
                {
                    assembly.Dispose();
                    continue;
                }
                if ((gameLibrary ? IsCoreContract(name) : IsReservedName(name) && bundled == null) ||
                    !(satellite ? resourceSatellites.TryAdd((source, path), assembly) : assemblies.TryAdd(name, assembly)))
                {
                    assembly.Dispose();
                    throw new InvalidDataException($"Duplicate or reserved assembly name '{name}' in '{path}'.");
                }
                if (name == "FSharp.Core" && !IsFSharp(assembly.Name))
                {
                    throw new InvalidDataException("Unexpected identity for FSharp.Core.");
                }
                AddModuleImage(assembly.MainModule, source, data, path);
                ReadLinkedModules(pe, metadata, assembly, source, path, linkedPaths, resolver);
                PrepareGlobalReferences(assembly.MainModule, metadata);
                ReadResources(pe, metadata, assembly, source, path, data);
                if (satellite) continue;

                foreach (var type in assembly.MainModule.GetTypes())
                {
                    types.Add((name, type.FullName), type);
                }
                foreach (var exported in assembly.MainModule.ExportedTypes)
                {
                    var root = exported;
                    while (root.DeclaringType is { } parent)
                    {
                        root = parent;
                    }

                    var key = (name, exported.FullName);
                    if (!root.IsForwarder)
                    {
                        if (root.Scope is not ModuleReference file) continue;
                        if (FindModule(assembly, file.Name)?.GetType(exported.FullName) is not { } target ||
                            !types.TryAdd(key, target) || forwarders.ContainsKey(key))
                        {
                            throw new BadImageFormatException($"Invalid exported type '{exported.FullName}' in '{name}'.");
                        }
                        continue;
                    }

                    if (root.Scope is not AssemblyNameReference destination || types.ContainsKey(key) ||
                        !forwarders.TryAdd(key, destination))
                    {
                        throw new InvalidDataException($"Invalid type forwarder '{exported.FullName}' in '{name}'.");
                    }
                }

                if (!gameLibrary && path == source.EntryPoint)
                {
                    entry = assembly;
                }
            }
            moduleDlls.ExceptWith(linkedPaths);
            if (moduleDlls.Count != 0)
            {
                throw new BadImageFormatException($"Expected an assembly manifest for '{moduleDlls.First()}'.");
            }
            return entry;
        }

        private static (string Name, byte[] Hash)? BundledFrameworkImage(PEReader pe, ReadOnlyMemory<byte> image, string path)
        {
            if (!pe.HasMetadata) return null;
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly) return null;
            var identity = metadata.GetAssemblyDefinition();
            if (!metadata.StringComparer.Equals(identity.Name, ExpressionLibraryName) &&
                !metadata.StringComparer.Equals(identity.Name, "Microsoft.CSharp")) return null;
            var name = metadata.GetString(identity.Name);
            if (!FrameworkLibraryHashes.TryGetValue(identity.GetAssemblyName().FullName!, out var expected) ||
                !PortableHostHash.Sha256(image.Span).AsSpan().SequenceEqual(expected))
            {
                throw new InvalidDataException($"Unsupported bundled framework library '{name}' in '{path}'. Include an unmodified supported {name}.dll.");
            }
            return (name, expected);
        }

        private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "mscorlib", "netstandard", "System", "WindowsBase", "Microsoft.CSharp", "Microsoft.VisualBasic",
            "Microsoft.VisualBasic.Core", "Microsoft.Win32.Registry", "Microsoft.Win32.Primitives"
        };

        private bool IsReservedName(string name) => ReservedHostName(name) || IsFrameworkName(name);

        private bool ReservedHostName(string name) => string.Equals(name, hostContract?.Name, StringComparison.OrdinalIgnoreCase);

        private static bool IsFrameworkName(string name) =>
            ReservedNames.Contains(name) || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase);

        // Only the game may supply non-core framework implementations (for example
        // Mono's System.dll). The SDK and the contracts defining CLI primitives stay intrinsic.
        private static readonly HashSet<string> CoreContracts = new(StringComparer.OrdinalIgnoreCase)
        {
            "mscorlib", "netstandard", "System.Private.CoreLib", "System.Runtime"
        };

        private bool IsCoreContract(string name) => ReservedHostName(name) || CoreContracts.Contains(name);

        internal bool HasImage(AssemblyNameReference scope, Mono.Cecil.ModuleDefinition requester) =>
            ScopeFor(requester).FindBinding(scope.Name) is { } binding && SameAssembly(scope, binding.Assembly.Name);

        internal bool IsHostContract(AssemblyNameReference name) => hostContract != null && name.Name == hostContract.Name && name.Version == hostContract.Version
            && name.PublicKeyToken is not { Length: > 0 };

        internal static bool IsFSharp(AssemblyNameReference name) => name.Name == "FSharp.Core" &&
            PlatformKey(name.PublicKeyToken);

        internal static bool IsFramework(AssemblyNameReference name)
        {
            // ILAsm emits this identity for ".assembly extern mscorlib {}". The reserved core library
            // can only resolve to the VM's statically bound framework surface.
            if (name.Name == "mscorlib" && name.Version == UnspecifiedVersion &&
                string.IsNullOrEmpty(name.Culture) && name.PublicKeyToken is not { Length: > 0 })
            {
                return true;
            }

            if (IsFSharp(name))
            {
                return true;
            }

            // Compare the eight token bytes without allocating a hex string for
            // each type conversion. Preserve the exact name/token combinations.
            return name.PublicKeyToken switch
            {
                [0x7c, 0xec, 0x85, 0xd7, 0xbe, 0xa7, 0x79, 0x8e] => name.Name == "System.Private.CoreLib",
                [0x31, 0xbf, 0x38, 0x56, 0xad, 0x36, 0x4e, 0x35] => name.Name == "WindowsBase",
                [0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89] => name.Name == "mscorlib" || IsFrameworkName(name.Name),
                [0xcc, 0x7b, 0x13, 0xff, 0xcd, 0x2d, 0xdd, 0x51] => name.Name == "netstandard" || IsFrameworkName(name.Name),
                var token => PlatformKey(token) && IsFrameworkName(name.Name)
            };
        }

        internal static AssemblyNameReference Scope(TypeReference type) => type.GetElementType().Scope switch
        {
            AssemblyNameReference reference => reference,
            Mono.Cecil.ModuleDefinition module => module.Assembly.Name,
            ModuleReference => type.Module.Assembly.Name,
            _ => throw new VmFaultException($"Unsupported metadata scope of '{type.FullName}'.")
        };

        internal TypeDefinition? Find(TypeReference type)
        {
            if (type is Mono.Cecil.GenericParameter or ArrayType or ByReferenceType or PointerType or FunctionPointerType)
            {
                return null;
            }

            type = Canonical(type.GetElementType());
            if (type is TypeDefinition own)
            {
                if (ScopeFor(own.Module).images.ContainsKey(own.Module)) return own;
                if (own.FullName == ManagedBcl.BigIntegerName && ManagedBcl.IsBigIntegerType(own)) return null;
            }
            var scope = Scope(type);
            if (ScopeFor(type.Module).FindBinding(scope, type.Module) is { } binding)
            {
                var (owner, assembly) = binding;
                if (!SameAssembly(scope, assembly.Name))
                {
                    throw new VmFaultException($"Mismatched reference '{scope.FullName}'.");
                }

                if (owner.types.TryGetValue((assembly.Name.Name, type.GetElementType().FullName), out var definition))
                {
                    return definition;
                }

                throw new VmFaultException($"Missing type '{type.FullName}' in '{assembly.Name.FullName}'.");
            }
            if (!IsHostContract(scope) && !IsFramework(scope))
            {
                if (IsStreamModule(type.Module))
                {
                    throw new FileNotFoundException(null, scope.FullName);
                }
                throw new VmFaultException($"Unmapped assembly '{scope.FullName}'.");
            }

            return null;
        }

        internal TypeReference CanonicalBigInteger(TypeReference type)
        {
            if (type is TypeDefinition) return type;
            if (Find(type) is { } supplied) return supplied;
            return ManagedBcl.IsBigIntegerType(type) ? BigIntegerDefinition() : type;
        }

        internal TypeDefinition BigIntegerDefinition()
        {
            // The default catalog also describes forwards from older framework facades.
            // Follow them into a compatible implementation supplied by the game.
            var intrinsic = ManagedBcl.BigIntegerType;
            var scope = intrinsic.Module.Assembly.Name;
            if (!assemblies.TryGetValue(scope.Name, out var supplied) || !string.IsNullOrEmpty(supplied.Name.Culture) ||
                !scope.PublicKeyToken.AsSpan().SequenceEqual(supplied.Name.PublicKeyToken))
            {
                return intrinsic;
            }
            return Find(WithScope(intrinsic, supplied.Name))!;
        }

        internal TypeReference Canonical(TypeReference type)
        {
            return ScopeFor(type.Module).CanonicalInScope(type);
        }

        private TypeReference CanonicalInScope(TypeReference type)
        {
            if (type is Mono.Cecil.TypeSpecification or TypeDefinition or Mono.Cecil.GenericParameter ||
                fallback == null && StreamResolver == null && linkedAssemblies.Count == 0 && forwarders.Count == 0 &&
                type.Scope?.MetadataScopeType != MetadataScopeType.ModuleReference)
            {
                return type;
            }
            if (canonicalTypes.TryGetValue(type, out var cached))
            {
                return cached;
            }

            if (type.Scope is { MetadataScopeType: MetadataScopeType.ModuleReference } moduleRef)
            {
                var origin = type.Module;
                if (!images.ContainsKey(origin) || FindModule(origin.Assembly, moduleRef.Name)?.GetType(type.FullName) is not { } target)
                {
                    throw new VmFaultException($"Missing type '{type.FullName}' in module '{moduleRef.Name}'.");
                }
                return canonicalTypes[type] = target;
            }
            if (type.Scope is Mono.Cecil.ModuleDefinition local && linkedAssemblies.Contains(local.Assembly))
            {
                return canonicalTypes[type] = local.GetType(type.FullName) ??
                    throw new VmFaultException($"Missing local type '{type.FullName}' in module '{local.Name}'.");
            }
            var scope = Scope(type);
            if (FindBinding(scope, type.Module) is not { } binding)
            {
                return type;
            }
            var (owner, facade) = binding;
            if ((fallback != null || owner.linkedAssemblies.Contains(facade)) &&
                owner.types.TryGetValue((facade.Name.Name, type.FullName), out var boundType))
            {
                Resolve(scope, type.Module?.Assembly);
                return canonicalTypes[type] = boundType;
            }
            if (!owner.forwarders.TryGetValue((facade.Name.Name, type.FullName), out var next))
            {
                return type;
            }

            Resolve(scope, type.Module?.Assembly);
            var seen = new HashSet<AssemblyDefinition> { facade };
            while (owner.FindBinding(next, facade.MainModule) is { } forwarded)
            {
                var destination = owner.Resolve(next, facade);
                owner = forwarded.Scope;
                if (!seen.Add(destination))
                {
                    throw new VmFaultException($"Cyclic type forwarder for '{type.FullName}'.");
                }

                if (owner.types.TryGetValue((destination.Name.Name, type.FullName), out var definition))
                {
                    canonicalTypes.Add(type, definition);
                    return definition;
                }
                if (!owner.forwarders.TryGetValue((destination.Name.Name, type.FullName), out next))
                {
                    throw new VmFaultException($"Missing forwarded type '{type.FullName}' in '{destination.Name.FullName}'.");
                }
                facade = destination;
            }
            if (!IsFramework(next) && !IsHostContract(next))
            {
                throw new VmFaultException($"Missing forwarder destination '{next.FullName}'.");
            }

            var external = WithScope(type, next);
            canonicalTypes.Add(type, external);
            return external;
        }

        private static TypeReference WithScope(TypeReference type, AssemblyNameReference scope)
        {
            var result = new TypeReference(type.Namespace, type.Name, type.Module, scope, type.IsValueType);
            if (type.DeclaringType != null)
            {
                result.DeclaringType = WithScope(type.DeclaringType, scope);
            }

            foreach (var parameter in type.GenericParameters)
            {
                result.GenericParameters.Add(new Mono.Cecil.GenericParameter(parameter.Name, result) { Attributes = parameter.Attributes });
            }

            return result;
        }

        private static bool SameAssembly(AssemblyNameReference reference, AssemblyNameReference actual) =>
            string.Equals(reference.FullName, actual.FullName, StringComparison.OrdinalIgnoreCase);

        private (PackageAssemblies Scope, AssemblyDefinition Assembly)? FindBinding(string name) =>
            assemblies.TryGetValue(name, out var assembly) ? (this, assembly) :
            resolvedStreamNames.TryGetValue(name, out var resolved) ? (ScopeFor(resolved.MainModule), resolved) : fallback?.FindBinding(name);

        private (PackageAssemblies Scope, AssemblyDefinition Assembly)? FindBinding(AssemblyNameReference name,
            Mono.Cecil.ModuleDefinition? requester = null)
        {
            if (fallback != null && requester != null && fallbackBindings.TryGetValue(requester, out var bindings) &&
                bindings.TryGetValue(name.FullName, out var prior))
            {
                return (fallback, prior);
            }
            if (FindBinding(name.Name) is { } binding)
            {
                // Loading a local image later can shadow the default image for new requesters.
                // All TypeRefs in a module that already resolved this AssemblyRef keep its binding.
                if (requester != null && binding.Scope == fallback && SameAssembly(name, binding.Assembly.Name))
                {
                    if (!fallbackBindings.TryGetValue(requester, out var bound))
                    {
                        fallbackBindings.Add(requester, bound = new(StringComparer.OrdinalIgnoreCase));
                    }
                    bound.Add(name.FullName, binding.Assembly);
                }
                return binding;
            }
            return StreamResolver != null && !IsFramework(name) && !IsHostContract(name) &&
                ResolveStreamName(new System.Reflection.AssemblyName(name.FullName)) is { } resolved
                ? (ScopeFor(resolved.MainModule), resolved) : null;
        }

        private AssemblyDefinition Resolve(AssemblyNameReference name, AssemblyDefinition? requester)
        {
            var scope = ScopeFor(requester?.MainModule);
            if (scope.FindBinding(name, requester?.MainModule) is { } binding && SameAssembly(name, binding.Assembly.Name))
                return binding.Assembly;
            return scope.FindResourceSatellite(name.Name, candidate => SameAssembly(name, candidate.Name), requester) ??
                scope.fallback?.FindResourceSatellite(name.Name, candidate => SameAssembly(name, candidate.Name), requester) ??
                throw new VmFaultException($"Missing package dependency '{name.FullName}'.");
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, (AssemblyDefinition?)null);
        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters _) => Resolve(name);

        internal AssemblyDefinition? ByDisplayName(System.Reflection.AssemblyName name, bool allowWeakVersionMismatch = false,
            AssemblyDefinition? requester = null)
        {
            if (name.Name == null) return null;
            var scope = ScopeFor(requester?.MainModule);
            if (scope.FindBinding(name.Name) is { } binding && MatchesDisplayName(name, binding.Assembly.Name, allowWeakVersionMismatch))
                return binding.Assembly;
            return scope.FindResourceSatellite(name.Name, candidate => MatchesDisplayName(name, candidate.Name, allowWeakVersionMismatch), requester) ??
                scope.fallback?.FindResourceSatellite(name.Name, candidate => MatchesDisplayName(name, candidate.Name, allowWeakVersionMismatch), requester);
        }

        internal static bool MatchesDisplayName(System.Reflection.AssemblyName name, AssemblyNameReference candidate,
            bool allowWeakVersionMismatch = false, bool allowHigherVersion = false)
        {
            var token = name.GetPublicKeyToken();
            bool weak = allowWeakVersionMismatch && token is not { Length: > 0 } && candidate.PublicKeyToken is not { Length: > 0 };
            return (weak || name.Version == null || (allowHigherVersion ? name.Version <= candidate.Version : name.Version == candidate.Version)) &&
                (name.CultureName == null || string.Equals(name.CultureName, candidate.Culture ?? "", StringComparison.OrdinalIgnoreCase)) &&
                (token == null || token.AsSpan().SequenceEqual(candidate.PublicKeyToken));
        }

        internal string PackagePath(Mono.Cecil.ModuleDefinition module) => ScopeFor(module).images[module].Path;
        internal bool IsVerifiedExpressionLibrary(Mono.Cecil.ModuleDefinition module) =>
            module.Assembly.Name.Name == ExpressionLibraryName &&
            FrameworkLibraryHashes.TryGetValue(module.Assembly.Name.FullName, out var sha256) && HasImageSha256(module, sha256);

        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mono.Cecil.ModuleDefinition, byte[]> imageHashes = new();

        internal bool HasImageSha256(Mono.Cecil.ModuleDefinition module, ReadOnlySpan<byte> sha256)
        {
            if (!imageHashes.TryGetValue(module, out var hash))
            {
                if (!ScopeFor(module).images.TryGetValue(module, out var image)) return false;
                imageHashes.Add(module, hash = PortableHostHash.Sha256(image.Data.Span));
            }
            return hash.AsSpan().SequenceEqual(sha256);
        }

        internal IReadOnlyCollection<AssemblyDefinition> Loaded =>
            resourceSatellites.Count == 0 ? assemblies.Values : assemblies.Values.Concat(resourceSatellites.Values).ToArray();

        internal T ReadMetadata<T>(Mono.Cecil.ModuleDefinition module, Func<MetadataReader, T> read) =>
            ReadImage(module, pe => read(pe.GetMetadataReader()));

        internal byte[] MethodBytes(MethodDefinition method) =>
            ReadImage(method.Module, pe => pe.GetMethodBody(method.RVA).GetILBytes() ?? []);

        private static MemoryStream OpenImageStream(ReadOnlyMemory<byte> data) =>
#if MANAGEDIL_LEGACY_HOST
            MemoryMarshal.TryGetArray(data, out var bytes)
                ? new LegacyHost.HostByteView(bytes.Array!, bytes.Offset, bytes.Count).OpenRead()
                : new LegacyHost.HostByteView(data.ToArray()).OpenRead();
#else
            MemoryMarshal.TryGetArray(data, out var bytes)
                ? new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false)
                : new MemoryStream(data.ToArray(), writable: false);
#endif

        private T ReadImage<T>(Mono.Cecil.ModuleDefinition module, Func<PEReader, T> read)
        {
            using var stream = OpenImageStream(ScopeFor(module).images[module].Data);
            using var pe = new PEReader(stream);
            return read(pe);
        }

        public void Dispose()
        {
            foreach (var provider in symbols.Values)
            {
                provider.Dispose();
            }

            symbols.Clear();
            foreach (var assembly in Loaded)
            {
                assembly.Dispose();
            }

            assemblies.Clear();
            linkedAssemblies.Clear();
            types.Clear();
            forwarders.Clear();
            canonicalTypes.Clear();
            images.Clear();
            streamModules.Clear();
            StreamResolver = null;
            resolvedStreamNames.Clear();
            fallbackBindings.Clear();
            resolvingStreamNames.Clear();
            streamBytes = 0;
            resources.Clear();
            resourcePackages.Clear();
            resourceSatellites.Clear();
            mixedAssemblyModules.Clear();
            foreach (var stream in streams)
            {
                stream.Dispose();
            }

            streams.Clear();
        }
    }
}
