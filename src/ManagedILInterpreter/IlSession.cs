using Mono.Cecil;

namespace ManagedILInterpreter;

/// <summary>A single serialized interpreter with private guest statics and explicit package-local assembly resolution.</summary>
public sealed partial class IlSession : IDisposable
{
    private readonly object gate = new();
    private ManagedVm? runtime;
    private AssemblyDefinition? entry;
    private readonly HashSet<MethodDefinition> prepared = [];

    private IlSession(ManagedVm vm, AssemblyDefinition entry) => (runtime, this.entry) = (vm, entry);

    public static IlSession Load(string entryPoint, IReadOnlyDictionary<string, byte[]> files,
        IlLimits? limits = null, params IlPackage[] libraries) => Load(new IlPackage(entryPoint, files), limits, libraries);

    public static IlSession Load(IlPackage package, IlLimits? limits = null, params IlPackage[] libraries)
        => Load(new IlSessionOptions(), package, limits, libraries);

    public static IlSession Load(IlSessionOptions options, IlPackage package, IlLimits? limits = null, params IlPackage[] libraries)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(libraries);
        foreach (var library in libraries) ArgumentNullException.ThrowIfNull(library);
        var vm = CreateVm(options, package, limits);
        try
        {
            return new IlSession(vm, vm.Open(package, libraries));
        }
        catch
        {
            vm.Dispose();
            throw;
        }
    }

    private static ManagedVm CreateVm(IlSessionOptions options, IlPackage package, IlLimits? limits) =>
        new(package.EntryPoint, limits ?? IlLimits.Default, new RuntimeProfile {
            PackageFileSystem = options.PackageFileSystem, SystemInformation = options.SystemInformation
        });

    /// <summary>Interpreter budget ticks in the most recent execution, including a failed call.</summary>
    public long LastInstructionCount
    {
        get { lock (gate) return (runtime ?? throw new ObjectDisposedException(nameof(IlSession))).InstructionCount; }
    }

    /// <summary>Calls an exact public static, non-generic method in the entry DLL. Void returns null.</summary>
    public object? InvokeStatic(string typeName, string methodName, Type returnType, Type[] parameterTypes, params object?[] arguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        ArgumentException.ThrowIfNullOrEmpty(methodName);
        ArgumentNullException.ThrowIfNull(returnType);
        ArgumentNullException.ThrowIfNull(parameterTypes);
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Length != parameterTypes.Length)
            throw new ArgumentException("The argument count must match the parameter signature.", nameof(arguments));
        if (returnType != typeof(void) && !ScalarType(returnType))
            throw new ArgumentException("Expected a scalar, string or void return type.", nameof(returnType));

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(runtime == null, this);
            var vm = runtime;
            var values = (object?[])arguments.Clone();
            var signature = (Type[])parameterTypes.Clone();
            for (int i = 0; i < signature.Length; i++)
            {
                var type = signature[i];
                if (!ScalarType(type) || (values[i] is null ? type != typeof(string) : values[i]!.GetType() != type))
                    throw new ArgumentException($"Argument {i} must match its declared scalar or string type.", nameof(arguments));
            }
            var owner = entry!.Modules.Select(module => module.GetType(typeName)).FirstOrDefault(type => type != null)
                ?? throw new TypeLoadException($"Type '{typeName}' was not found in '{entry.Name.Name}'.");
            var method = owner.Methods.SingleOrDefault(m => m.Name == methodName && m.IsPublic && m.IsStatic && m.HasBody &&
                !m.IsConstructor && !m.HasGenericParameters && !m.DeclaringType.HasGenericParameters &&
                m.CallingConvention == MethodCallingConvention.Default && Matches(m.ReturnType, returnType) &&
                m.Parameters.Count == signature.Length && m.Parameters.Select((p, i) => Matches(p.ParameterType, signature[i])).All(match => match))
                ?? throw new MissingMethodException(typeName, methodName);
            if (!prepared.Contains(method))
            {
                vm.CheckReachableMethods([method]);
                prepared.Add(method);
            }
            return vm.Boundary(vm.Call(method, GenericContext.Empty, null, values));
        }
    }

    private static bool Matches(TypeReference type, Type declared) => type is not TypeSpecification &&
        type.FullName == declared.FullName && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type));

    private static readonly Type[] BoundaryTypes = [typeof(string), typeof(bool), typeof(byte), typeof(sbyte),
        typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double)];

    private static bool ScalarType(Type type) => Array.IndexOf(BoundaryTypes, type) >= 0;

    public void Dispose()
    {
        lock (gate)
        {
            if (runtime == null) return;
            var vm = runtime;
            runtime = null;
            entry = null;
            prepared.Clear();
            vm.Dispose();
        }
    }
}
