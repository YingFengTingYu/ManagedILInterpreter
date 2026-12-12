using Mono.Cecil;

namespace ManagedILInterpreter;

/// <summary>A single serialized interpreter with private guest statics and explicit package-local assembly resolution.</summary>
public sealed partial class IlSession : IDisposable
{
    private readonly object gate = new();
    private ManagedVm? runtime;
    private AssemblyDefinition? entry;
    private readonly HashSet<MethodDefinition> prepared = [];

    private readonly IlSessionOptions options;
    private readonly IlLimits limits;
    private IlPackage[] libraries;

    private IlSession(ManagedVm vm, AssemblyDefinition entry, IlSessionOptions options, IlLimits limits, IlPackage[] libraries)
        => (runtime, this.entry, this.options, this.limits, this.libraries) = (vm, entry, options, limits, libraries);

    public static IlSession Load(string entryPoint, IReadOnlyDictionary<string, byte[]> files,
        IlLimits? limits = null, params IlPackage[] libraries) => Load(new IlPackage(entryPoint, files), limits, libraries);

    public static IlSession Load(IlPackage package, IlLimits? limits = null, params IlPackage[] libraries)
        => Load(new IlSessionOptions(), package, limits, libraries);

    public static IlSession Load(IlSessionOptions options, IlPackage package, IlLimits? limits = null, params IlPackage[] libraries)
    {
        PortableHostGuards.ThrowIfNull(options);
        PortableHostGuards.ThrowIfNull(package);
        PortableHostGuards.ThrowIfNull(libraries);
        libraries = (IlPackage[])libraries.Clone();
        foreach (var library in libraries) PortableHostGuards.ThrowIfNull(library);
        limits ??= IlLimits.Default;
        var vm = CreateVm(options, package, limits);
        try
        {
            return new IlSession(vm, vm.Open(package, libraries), options, limits, libraries);
        }
        catch
        {
            vm.Dispose();
            throw;
        }
    }

    private static ManagedVm CreateVm(IlSessionOptions options, IlPackage package, IlLimits? limits) =>
        new(package.EntryPoint, limits ?? IlLimits.Default, new RuntimeProfile {
            ValidateOnDemand = options.ValidateOnDemand,
            PackageFileSystem = options.PackageFileSystem, SystemInformation = options.SystemInformation,
#if MANAGEDIL_FRAME_TIMER_PROBE
            FrameClockMilliseconds = options.FrameClockMilliseconds,
#endif
        });

    /// <summary>Interpreter budget ticks in the most recent execution, including a failed call.</summary>
    public long LastInstructionCount
    {
        get { lock (gate) return (runtime ?? throw new ObjectDisposedException(nameof(IlSession))).InstructionCount; }
    }

    /// <summary>Calls an exact public static, non-generic method in the entry DLL. Void returns null.</summary>
    public object? InvokeStatic(string typeName, string methodName, Type returnType, Type[] parameterTypes, params object?[] arguments)
    {
        lock (gate)
        {
            var vm = Runtime;
            var owner = EntryType(typeName);
            return InvokeMember(vm, owner, null, methodName, returnType, parameterTypes, arguments);
        }
    }

    internal const int DefaultWorkBatchSize = 64;

    /// <summary>Runs up to maxCallbacks queued items on the caller's thread. Returns true if work remains, including pending host I/O.</summary>
    public bool RunPendingWork(int maxCallbacks = DefaultWorkBatchSize)
    {
        lock (gate) return Runtime.RunPendingWork(maxCallbacks);
    }

    private ManagedVm Runtime => runtime ?? throw new ObjectDisposedException(nameof(IlSession));

    private TypeDefinition EntryType(string name)
    {
        PortableHostGuards.ThrowIfNullOrEmpty(name);
        return entry!.Modules.Select(m => m.GetType(name)).FirstOrDefault(t => t != null)
            ?? throw new TypeLoadException($"Type '{name}' was not found in '{entry.Name.Name}'.");
    }

    private object? InvokeMember(ManagedVm vm, TypeDefinition owner, GuestObject? receiver, string name,
        Type resultType, Type[] parameterTypes, object?[] arguments, bool construct = false, bool awaitTask = false)
    {
        PortableHostGuards.ThrowIfNullOrEmpty(name);
        PortableHostGuards.ThrowIfNull(resultType);
        PortableHostGuards.ThrowIfNull(parameterTypes);
        PortableHostGuards.ThrowIfNull(arguments);
        if (arguments.Length != parameterTypes.Length)
            throw new ArgumentException("The argument count must match the parameter signature.", nameof(arguments));
        if (resultType != typeof(void) && !BoundaryType(resultType))
            throw new ArgumentException("Unsupported boundary return type.", nameof(resultType));

        var signature = (Type[])parameterTypes.Clone();
        var values = (object?[])arguments.Clone();
        for (int i = 0; i < signature.Length; i++)
        {
            var type = signature[i];
            if (type == null || !BoundaryType(type) || (values[i] == null ? type.IsValueType : values[i]!.GetType() != type))
                throw new ArgumentException($"Argument {i} does not match its boundary type.", nameof(arguments));
        }

        var seen = new HashSet<TypeDefinition>();
        MethodDefinition? method = null;
        for (TypeDefinition? current = owner; current != null && seen.Add(current);)
        {
            method = current.Methods.SingleOrDefault(m => m.Name == name && m.IsPublic && m.HasBody &&
                m.IsStatic == (receiver == null && !construct) && m.IsConstructor == construct &&
                !m.HasGenericParameters && !current.HasGenericParameters && m.CallingConvention == MethodCallingConvention.Default &&
                (awaitTask ? AsyncResultType(m.ReturnType) is { } item && Matches(vm, item, resultType) : Matches(vm, m.ReturnType, resultType)) && m.Parameters.Count == signature.Length &&
                m.Parameters.Select((p, i) => Matches(vm, p.ParameterType, signature[i])).All(ok => ok));
            if (method != null || receiver == null || current.BaseType == null) break;
            current = vm.FindGuestType(current.BaseType);
        }
        if (method == null) throw new MissingMethodException(owner.FullName, name);
        if (!prepared.Contains(method))
        {
            vm.CheckReachableMethods([method]);
            prepared.Add(method);
        }

        Dictionary<byte[], byte[]>? arrays = null;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is byte[] bytes)
            {
                arrays ??= new();
                if (!arrays.TryGetValue(bytes, out var copy))
                {
                    copy = (byte[])vm.NewArray(method.Module.TypeSystem.Byte, GenericContext.Empty, bytes.Length);
                    bytes.CopyTo(copy, 0);
                    arrays.Add(bytes, copy);
                }
                values[i] = copy;
            }
            else if (values[i] is Enum number)
                values[i] = Convert.ChangeType(number, Enum.GetUnderlyingType(signature[i]), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (construct) return vm.NewObject(method, GenericContext.Empty, values);
        var result = vm.Call(method, GenericContext.Empty, receiver, values);
        return awaitTask ? result : ExportResult(vm, resultType, result);
    }

    private static object? ExportResult(ManagedVm vm, Type resultType, object? result)
    {
        if (result is byte[] output) return output.Clone();
        if (result is decimal) return result;
        if (resultType.IsEnum) return Enum.ToObject(resultType, result is GuestEnum e ? e.Value : result!);
        return vm.Boundary(result);
    }

    private static bool Matches(ManagedVm vm, TypeReference type, Type declared)
    {
        if (type is ArrayType array)
            return declared == typeof(byte[]) && array.IsVector && Matches(vm, array.ElementType, typeof(byte));
        if (type is TypeSpecification || type.FullName.Replace('/', '+') != declared.FullName) return false;
        if (!declared.IsEnum) return PackageAssemblies.IsFramework(PackageAssemblies.Scope(type));
        var definition = EnumDefinition(vm, type);
        return definition != null &&
            string.Equals(definition.Module.Assembly.Name.FullName, declared.Assembly.FullName, StringComparison.OrdinalIgnoreCase) &&
            definition.Fields.FirstOrDefault(f => !f.IsStatic)?.FieldType.FullName == Enum.GetUnderlyingType(declared).FullName;
    }

    private static TypeDefinition? EnumDefinition(ManagedVm vm, TypeReference type) =>
        type.IsValueType && (vm.FindGuestType(type) ?? ManagedBcl.FrameworkTypeDefinition(type)) is { IsEnum: true } definition
            ? definition : null;

    private static readonly Type[] BoundaryTypes = [typeof(string), typeof(bool), typeof(byte), typeof(sbyte),
        typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double),
        typeof(decimal), typeof(byte[])];

    private static bool BoundaryType(Type type) => type.IsEnum || Array.IndexOf(BoundaryTypes, type) >= 0;

    public void Dispose()
    {
        lock (gate)
        {
            if (runtime == null) return;
            var vm = runtime;
            runtime = null;
            entry = null;
            prepared.Clear();
            instances.Clear();
            libraries = [];
            vm.Dispose();
        }
    }
}
