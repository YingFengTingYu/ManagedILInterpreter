using Mono.Cecil;
using System.Runtime.CompilerServices;

namespace ManagedILInterpreter
{
    internal sealed partial class PackageAssemblies
    {
        // Keep a scope alive while any of its metadata is reachable. The root only
        // holds active contexts strongly through the VM's context list.
        private static readonly ConditionalWeakTable<ModuleDefinition, PackageAssemblies> StreamScopes = new();
        private static long nextScope;
        private readonly PackageAssemblies? fallback;
        private readonly long scopeId;
        private readonly HashSet<ModuleDefinition> streamModules = [];
        private readonly Dictionary<string, AssemblyDefinition> resolvedStreamNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ModuleDefinition, Dictionary<string, AssemblyDefinition>> fallbackBindings = [];
        private readonly HashSet<string> resolvingStreamNames = new(StringComparer.OrdinalIgnoreCase);
        private int streamBytes;

        internal Func<System.Reflection.AssemblyName, AssemblyDefinition?>? StreamResolver { get; set; }

        private readonly FrameworkPack? framework;
        internal PackageAssemblies(System.Reflection.AssemblyName? hostContract, FrameworkPack? framework = null)
            => (this.hostContract, this.framework) = (hostContract, framework);

        internal PackageAssemblies(PackageAssemblies fallback)
        {
            this.fallback = fallback;
            hostContract = fallback.hostContract;
            framework = fallback.framework;
            scopeId = Interlocked.Increment(ref nextScope);
        }

        internal static PackageAssemblies? CustomScope(ModuleDefinition? module) =>
            module != null && StreamScopes.TryGetValue(module, out var scope) ? scope : null;

        internal static long CustomScopeId(ModuleDefinition? module) => CustomScope(module)?.scopeId ?? 0;
        internal long StreamScopeId => scopeId;

        internal static PackageAssemblies? CustomTypeScope(TypeReference type) => type switch
        {
            GenericInstanceType instance => CustomTypeScope(instance.ElementType) ??
                instance.GenericArguments.Select(CustomTypeScope).FirstOrDefault(scope => scope != null),
            FunctionPointerType pointer => CustomTypeScope(pointer.ReturnType) ??
                pointer.Parameters.Select(parameter => CustomTypeScope(parameter.ParameterType)).FirstOrDefault(scope => scope != null),
            TypeSpecification specification => CustomTypeScope(specification.ElementType),
            _ => CustomScope(type.Scope as ModuleDefinition)
        };

        internal static PackageAssemblies? CacheScope(TypeReference type) =>
            CustomTypeScope(type) ?? OriginatingScope(type);

        private static PackageAssemblies? OriginatingScope(TypeReference type) => CustomScope(type.Module) ?? type switch
        {
            GenericInstanceType instance => OriginatingScope(instance.ElementType) ??
                instance.GenericArguments.Select(OriginatingScope).FirstOrDefault(scope => scope != null),
            FunctionPointerType pointer => OriginatingScope(pointer.ReturnType) ??
                pointer.Parameters.Select(parameter => OriginatingScope(parameter.ParameterType)).FirstOrDefault(scope => scope != null),
            TypeSpecification specification => OriginatingScope(specification.ElementType),
            _ => null
        };

        private PackageAssemblies ScopeFor(ModuleDefinition? module) =>
            module == null ? this : CustomScope(module) ?? fallback ?? this;

        internal bool IsStreamModule(ModuleDefinition module) => ScopeFor(module).streamModules.Contains(module);
        internal int StreamCount => streamModules.Count;
        internal int StreamBytes => streamBytes;

        internal AssemblyDefinition? ResolveStreamName(System.Reflection.AssemblyName name, AssemblyDefinition? requester = null)
        {
            var scope = ScopeFor(requester?.MainModule);
            if (name.Name is not { Length: > 0 } key || IsReservedName(key) ||
                scope.StreamResolver is not { } resolver || !scope.resolvingStreamNames.Add(key)) return null;
            try
            {
                if (resolver(name) is not { } resolved) return null;
                if (!string.Equals(key, resolved.Name.Name, StringComparison.OrdinalIgnoreCase) ||
                    !MatchesDisplayName(name, resolved.Name))
                {
                    throw new FileLoadException($"The assembly resolver returned a different identity for '{name.FullName}'.", name.FullName);
                }
                if (scope.FindBinding(key) is { } existing && existing.Assembly != resolved)
                {
                    throw new FileLoadException($"A different image for '{key}' already exists in this load context.", name.FullName);
                }
                if (!scope.assemblies.ContainsKey(key)) scope.resolvedStreamNames.TryAdd(key, resolved);
                return resolved;
            }
            finally { scope.resolvingStreamNames.Remove(key); }
        }

        internal AssemblyDefinition LoadStream(byte[] image, byte[]? pdb, int remainingCount, int remainingBytes, out bool added)
        {
            // Stage all metadata first. A malformed image must not reserve a name or install
            // part of a type table in a session which catches the load exception and retries.
            added = false;
            using var staging = new PackageAssemblies(hostContract, framework);
            const string path = "stream.dll";
            AssemblyDefinition assembly;
            try
            {
                assembly = staging.AddPackage(new IlPackage(path, new Dictionary<string, byte[]> { [path] = image }), false, this)!;
            }
            catch (Exception ex) when (ex is EndOfStreamException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
            {
                throw new BadImageFormatException("Invalid streamed managed image.", ex);
            }
            catch (InvalidDataException ex)
            {
                throw new FileLoadException(ex.Message, ex);
            }
            if (assemblies.TryGetValue(assembly.Name.Name, out var old) ||
                resolvedStreamNames.TryGetValue(assembly.Name.Name, out old))
            {
                if (SameAssembly(assembly.Name, old.Name) && assembly.MainModule.Mvid == old.MainModule.Mvid)
                {
                    return old;
                }
                throw new FileLoadException($"A different image for '{assembly.Name.Name}' already exists in this load context.");
            }
            if (remainingCount <= 0 || image.Length > remainingBytes)
            {
                throw new VmLimitException("The mod exceeded its streamed assembly budget.");
            }
            bool keepSymbols = pdb is { Length: > 0 } && staging.AttachSymbols(assembly.MainModule, pdb);
            if (keepSymbols && pdb!.Length > remainingBytes - image.Length)
            {
                throw new VmLimitException("The mod exceeded its streamed assembly and symbol budget.");
            }

            assemblies.Add(assembly.Name.Name, assembly);
            foreach (var item in staging.types)
            {
                types.Add(item.Key, item.Value);
            }

            foreach (var item in staging.forwarders)
            {
                forwarders.Add(item.Key, item.Value);
            }

            foreach (var item in staging.resources)
            {
                resources.Add(item.Key, item.Value);
            }

            var stored = staging.images[assembly.MainModule];
            images.Add(assembly.MainModule, (stored.Data, "stream/" + assembly.MainModule.Mvid.ToString("N") + ".dll"));
            streams.AddRange(staging.streams);
            if (keepSymbols)
            {
                symbols.Add(assembly.MainModule, staging.symbols[assembly.MainModule]);
                staging.symbols.Clear();
                streamBytes += pdb!.Length;
            }
            staging.assemblies.Clear();
            staging.streams.Clear();
            streamModules.Add(assembly.MainModule);
            if (fallback != null)
            {
                StreamScopes.Add(assembly.MainModule, this);
            }
            streamBytes += image.Length;
            added = true;
            return assembly;
        }
    }
}
