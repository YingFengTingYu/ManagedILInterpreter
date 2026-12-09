using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        internal int StreamImageCount { get; init; }
        internal int StreamImageBytes { get; init; }
    }

    internal static partial class ManagedBcl
    {
        private const string LoaderType = "System.Runtime.Loader.AssemblyLoadContext";

        internal static bool IsAssemblyStreamApi(MethodReference method) =>
            CapabilityType(method.DeclaringType, LoaderType, "System.Runtime.Loader") &&
            method.CallingConvention == MethodCallingConvention.Default && !method.ExplicitThis &&
            !method.HasGenericParameters && method is not MethodSpecification && (method.Name, method.HasThis) switch
            {
                ("get_Default", false) => method.Parameters.Count == 0 && method.ReturnType.FullName == LoaderType,
                ("GetLoadContext", false) => method.Parameters is [{ ParameterType.FullName: "System.Reflection.Assembly" }] &&
                    method.ReturnType.FullName == LoaderType,
                ("get_All", false) => IsSequence(method, LoaderType),
                ("LoadFromStream", true) => method.ReturnType.FullName == "System.Reflection.Assembly" &&
                    method.Parameters.Count is 1 or 2 && method.Parameters.All(p => p.ParameterType.FullName == "System.IO.Stream"),
                ("LoadFromAssemblyName", true) => method.ReturnType.FullName == "System.Reflection.Assembly" &&
                    method.Parameters is [{ ParameterType.FullName: "System.Reflection.AssemblyName" }],
                (".ctor", true) => method.ReturnType.MetadataType == MetadataType.Void &&
                    method.Parameters is [{ ParameterType.FullName: "System.String" }, { ParameterType.FullName: "System.Boolean" }],
                ("Unload", true) => method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Void,
                ("get_IsCollectible", true) => method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Boolean,
                ("get_Name" or "ToString", true) => method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.String,
                ("get_Assemblies", true) => IsSequence(method, "System.Reflection.Assembly"),
                ("add_Unloading" or "remove_Unloading", true) => method.ReturnType.MetadataType == MetadataType.Void &&
                    method.Parameters is [{ ParameterType: GenericInstanceType action }] &&
                    action.ElementType.FullName == "System.Action`1" && action.GenericArguments is [{ FullName: LoaderType }],
                ("add_Resolving" or "remove_Resolving", true) => method.ReturnType.MetadataType == MetadataType.Void &&
                    method.Parameters is [{ ParameterType: GenericInstanceType resolve }] &&
                    resolve.ElementType.FullName == "System.Func`3" && resolve.GenericArguments is
                        [{ FullName: LoaderType }, { FullName: "System.Reflection.AssemblyName" }, { FullName: "System.Reflection.Assembly" }],
                _ => false
            };

        private static bool IsSequence(MethodReference method, string element) =>
            method.Parameters.Count == 0 && method.ReturnType is GenericInstanceType sequence &&
            sequence.ElementType.FullName == "System.Collections.Generic.IEnumerable`1" &&
            sequence.GenericArguments is [{ FullName: var name }] && name == element;

        internal sealed class GuestLoadContext(TypeReference type, PackageAssemblies scope, string? name, bool collectible) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            internal PackageAssemblies Scope { get; } = scope;
            internal string? Name { get; } = name;
            internal bool Collectible { get; } = collectible;
            internal bool Unloaded { get; set; }
            internal object? Unloading;
            internal object? Resolving;
        }

        private static readonly ConditionalWeakTable<PackageAssemblies, GuestLoadContext> StreamContexts = new();

        private static TypeReference LoaderMetadata(TypeReference type) => FrameworkTypeDefinition(type) ?? type;

        // A framework descriptor in a MemberRef can carry the caller's module.
        // Cache shared framework values with catalog metadata whenever available.
        private static TypeReference CacheFrameworkDescriptor(TypeReference type)
        {
            if (PackageAssemblies.CacheScope(type) == null) return type;
            if (type is GenericInstanceType generic)
            {
                var descriptor = new GenericInstanceType(CacheFrameworkDescriptor(generic.ElementType));
                foreach (var argument in generic.GenericArguments) descriptor.GenericArguments.Add(CacheFrameworkDescriptor(argument));
                return descriptor;
            }
            return type is not (TypeSpecification or GenericParameter) &&
                PackageAssemblies.CustomTypeScope(type) == null &&
                FrameworkTypeDefinition(type) is { } framework &&
                (type.MetadataType == framework.MetadataType || type.MetadataType is MetadataType.Class or MetadataType.ValueType)
                ? framework : type;
        }

        private static GuestLoadContext DefaultStreamContext(ManagedVm vm, TypeReference type) =>
            vm.StreamContext ??= new(LoaderMetadata(type), vm.Assemblies, "Default", false);

        private static GuestLoadContext ContextOf(ManagedVm vm, TypeReference type, AssemblyDefinition assembly) =>
            PackageAssemblies.CustomScope(assembly.MainModule) is { } scope && StreamContexts.TryGetValue(scope, out var context)
                ? context : DefaultStreamContext(vm, type);

        private static bool TryAssemblyStream(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (vm.Profile.StreamImageCount == 0 || !IsAssemblyStreamApi(site))
            {
                return false;
            }
            switch (site.Name)
            {
                case "get_Default":
                    result = DefaultStreamContext(vm, site.DeclaringType); return true;
                case "GetLoadContext":
                    PortableHostGuards.ThrowIfNull(args[0], "assembly");
                    result = args[0] switch
                    {
                        GuestAssembly guest => ContextOf(vm, site.DeclaringType, guest.Definition),
                        CoreLibraryAssembly => DefaultStreamContext(vm, site.DeclaringType),
                        _ => null
                    };
                    return true;
                case "get_All":
                    var contexts = vm.ActiveStreamContexts;
                    var all = Sequence(contexts.Count + 1);
                    all.SetValue(DefaultStreamContext(vm, site.DeclaringType), 0);
                    for (int i = 0; i < contexts.Count; i++) all.SetValue(contexts[i], i + 1);
                    result = all;
                    return true;
                case ".ctor" when target == null:
                    var scope = new PackageAssemblies(vm.Assemblies);
                    var custom = new GuestLoadContext(LoaderMetadata(site.DeclaringType), scope, (string?)args[0], (bool)args[1]!);
                    vm.RegisterStreamContext(custom);
                    StreamContexts.Add(scope, custom);
                    result = custom;
                    return true;
                case "get_Name" when target is GuestLoadContext context: result = context.Name; return true;
                case "ToString" when target is GuestLoadContext context:
                    result = vm.PublishString($"\"{context.Name}\" {LoaderType} #{context.Scope.StreamScopeId}");
                    return true;
                case "get_IsCollectible" when target is GuestLoadContext context: result = context.Collectible; return true;
                case "get_Assemblies" when target is GuestLoadContext context:
                    var loaded = context.Scope.Loaded;
                    var assemblies = Sequence(loaded.Count);
                    int index = 0;
                    foreach (var definition in loaded) assemblies.SetValue(ReflectAssembly(definition), index++);
                    result = assemblies;
                    return true;
                case "add_Unloading" or "remove_Unloading" when target is GuestLoadContext context:
                    context.Unloading = MergeDelegates(vm, (BclDelegate?)context.Unloading,
                        (BclDelegate?)args[0], site.Name == "add_Unloading");
                    return true;
                case "add_Resolving" or "remove_Resolving" when target is GuestLoadContext context:
                    EnsureActive(context);
                    var handlers = MergeDelegates(vm, (BclDelegate?)context.Resolving,
                        (BclDelegate?)args[0], site.Name == "add_Resolving");
                    context.Resolving = handlers;
                    context.Scope.StreamResolver = handlers == null ? null : request => InvokeResolver(vm, context, request);
                    return true;
                case "Unload" when target is GuestLoadContext context:
                    if (!context.Collectible) throw new InvalidOperationException("This assembly load context is not collectible.");
                    if (context.Unloaded) return true;
                    context.Unloaded = true;
                    vm.ActiveStreamContexts.Remove(context);
                    context.Resolving = null;
                    context.Scope.StreamResolver = null;
                    var unloading = (BclDelegate?)context.Unloading;
                    context.Unloading = null;
                    if (unloading != null) InvokeDelegate(vm, unloading, [context]);
                    return true;
                case "LoadFromAssemblyName" when target is GuestLoadContext context:
                    EnsureActive(context);
                    var identity = (AssemblyName?)args[0] ?? throw new ArgumentNullException("assemblyName");
                    var named = context.Scope.ByDisplayName(identity, vm.Profile.MonoCompatibility) ?? Catalog.Value.ByDisplayName(identity)
                        ?? context.Scope.ResolveStreamName(identity)
                        ?? throw new FileNotFoundException(null, identity.FullName);
                    result = ReflectModuleAssembly(named.MainModule);
                    return true;
                case "LoadFromStream" when target is GuestLoadContext context:
                    PortableHostGuards.ThrowIfNull(args[0], "assembly");
                    EnsureActive(context);
                    var image = ReadImage(args[0]!);
                    var pdb = args.Length == 2 && args[1] != null ? ReadImage(args[1]!) : null;
                    EnsureActive(context);
                    var (count, bytes) = vm.RemainingAssemblyStreamBudget();
                    var assembly = context.Scope.LoadStream(image, pdb, count, bytes, out bool added);
                    var reflected = ReflectAssembly(assembly);
                    if (added) NotifyAssemblyLoaded(vm, reflected);
                    result = reflected;
                    return true;
                default: return false;
            }

            Array Sequence(int count) => vm.NewArray(((GenericInstanceType)site.ReturnType).GenericArguments[0], GenericContext.Empty, count);

            static void EnsureActive(GuestLoadContext context)
            {
                if (context.Unloaded) throw new InvalidOperationException("The assembly load context is unloading.");
            }

            byte[] ReadImage(object input)
            {
                long length, position;
                if (input is MemoryBuffer memory)
                {
                    length = memory.Stream.Length;
                    position = memory.Stream.Position;
                }
                else if (input is GuestObject guest)
                {
                    length = (long)StreamCall(guest, "get_Length", site.Module.TypeSystem.Int64)!;
                    position = (long)StreamCall(guest, "get_Position", site.Module.TypeSystem.Int64)!;
                }
                else
                {
                    throw new ArgumentException("Expected a guest stream.");
                }

                long remaining = checked(length - position);
                if (remaining < 0)
                {
                    throw new BadImageFormatException("The stream position is past the end of the image.");
                }

                if (remaining > vm.Profile.StreamImageBytes)
                {
                    throw new VmLimitException("Assembly stream exceeds the configured byte budget.");
                }

                for (long charged = 0; charged < remaining; charged += ManagedVm.MaxBlockBytes)
                {
                    vm.ChargeBlock((int)Math.Min(ManagedVm.MaxBlockBytes, remaining - charged));
                }
                var bytes = new byte[(int)remaining];
                if (input is MemoryBuffer buffer)
                {
                    buffer.Stream.ReadExactly(bytes);
                }
                else
                {
                    vm.TrackScalarArray(new ArrayType(site.Module.TypeSystem.Byte), bytes);
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int count = (int)StreamCall((GuestObject)input, "Read", site.Module.TypeSystem.Int32, bytes, offset, bytes.Length - offset)!;
                        if (count <= 0 || count > bytes.Length - offset)
                        {
                            throw new EndOfStreamException();
                        }

                        offset += count;
                    }
                }
                return bytes;
            }

            object? StreamCall(GuestObject stream, string name, TypeReference returns, params object?[] inputs)
            {
                var method = new MethodReference(name, returns, site.Parameters[0].ParameterType) { HasThis = true };
                if (inputs.Length != 0)
                {
                    method.Parameters.Add(new(new ArrayType(site.Module.TypeSystem.Byte)));
                    method.Parameters.Add(new(site.Module.TypeSystem.Int32));
                    method.Parameters.Add(new(site.Module.TypeSystem.Int32));
                }
                return vm.Call(method, GenericContext.Empty, stream, inputs, virtualCall: true);
            }
        }

        private static void NotifyAssemblyLoaded(ManagedVm vm, GuestAssembly reflected)
        {
            if (vm.Domain.AssemblyLoadHandlers is not BclDelegate notifications) return;
            // A notification handler cannot roll back the committed image.
            using var boundary = new IlMachine.ExceptionBoundary();
            try { InvokeDelegate(vm, notifications, [vm.Domain, new GuestAssemblyLoadArgs(reflected)]); }
            catch (Exception ex) when (IlMachine.Catchable(ex)) { }
        }

        private static AssemblyDefinition? InvokeResolver(ManagedVm vm, GuestLoadContext context, AssemblyName requested)
        {
            if (context.Resolving is not BclDelegate handlers || context.Unloaded) return null;
            object?[] arguments = [context, requested];
            for (int i = 0; i < handlers.Count; i++)
            {
                var value = InvokeDelegate(vm, handlers.Leaf(i), arguments);
                if (context.Unloaded) return null;
                if (value == null) continue;
                if (value is not GuestAssembly assembly ||
                    !context.Collectible && ContextOf(vm, context.Type, assembly.Definition).Collectible)
                {
                    throw new FileLoadException($"Invalid resolved assembly for '{requested.FullName}'.", requested.FullName);
                }
                return assembly.Definition;
            }
            return null;
        }
    }

    internal partial class ManagedVm
    {
        // A cache containing a Cecil definition or a value which retains one may
        // outlive its entry only as long as the owning context remains reachable.
        internal sealed class AssemblyTypeCache<TKey, TValue> where TKey : notnull
        {
            private readonly Dictionary<TKey, TValue> session = [];
            private readonly PortableResettableWeakTable<PackageAssemblies, Dictionary<TKey, TValue>> scoped = new();

            internal Dictionary<TKey, TValue> For(TypeReference type) =>
                ForScope(PackageAssemblies.CacheScope(type));

            internal Dictionary<TKey, TValue> ForScope(PackageAssemblies? scope) =>
                scope == null ? session : scoped.GetValue(scope, static _ => new());

            internal void Clear()
            {
                session.Clear();
                scoped.Clear();
            }
        }

        internal ManagedBcl.GuestLoadContext? StreamContext { get; set; }
        internal List<ManagedBcl.GuestLoadContext> ActiveStreamContexts { get; } = [];
        private readonly List<WeakReference<PackageAssemblies>> streamScopes = [];

        internal void RegisterStreamContext(ManagedBcl.GuestLoadContext context)
        {
            // Bound metadata for empty contexts as well as for admitted PE images.
            if (streamScopes.Count >= 4_096)
            {
                streamScopes.RemoveAll(static scope => !scope.TryGetTarget(out _));
                if (streamScopes.Count >= 4_096) throw new VmLimitException("The mod exceeded its assembly load context budget.");
            }
            ActiveStreamContexts.Add(context);
            streamScopes.Add(new(context.Scope));
        }

        internal (int Count, int Bytes) RemainingAssemblyStreamBudget()
        {
            int count = Profile.StreamImageCount - Assemblies.StreamCount;
            int bytes = Profile.StreamImageBytes - Assemblies.StreamBytes;
            for (int i = streamScopes.Count - 1; i >= 0; i--)
            {
                if (streamScopes[i].TryGetTarget(out var scope))
                {
                    count -= scope.StreamCount;
                    bytes -= scope.StreamBytes;
                }
                else
                {
                    streamScopes.RemoveAt(i);
                }
            }
            return (count, bytes);
        }

        internal AssemblyDefinition[] AllGuestAssemblies()
        {
            var loaded = new List<AssemblyDefinition>(Assemblies.Loaded);
            foreach (var weak in streamScopes)
            {
                if (weak.TryGetTarget(out var scope)) loaded.AddRange(scope.Loaded);
            }
            return loaded.ToArray();
        }

        private void DisposeStreamContexts()
        {
            StreamContext = null;
            ActiveStreamContexts.Clear();
            foreach (var weak in streamScopes)
            {
                if (weak.TryGetTarget(out var scope)) scope.Dispose();
            }
            streamScopes.Clear();
        }
    }
}
