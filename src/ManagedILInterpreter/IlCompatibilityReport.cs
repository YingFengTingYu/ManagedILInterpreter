using Mono.Cecil;

namespace ManagedILInterpreter;

public sealed record IlDependency(string Requester, string Requested, string? Supplied, string? PackagePath);
public sealed record IlEntryMethod(string Signature, bool Callable)
{
    public bool IsStatic { get; init; }
}
public sealed record IlCompatibilityIssue(string Source, string Message);

public sealed class IlCompatibilityReport
{
    private readonly List<IlDependency> dependencies = [];
    private readonly List<IlEntryMethod> methods = [];
    private readonly List<IlCompatibilityIssue> issues = [];

    public IReadOnlyList<IlDependency> Dependencies => dependencies.AsReadOnly();
    public IReadOnlyList<IlEntryMethod> Methods => methods.AsReadOnly();
    public IReadOnlyList<IlCompatibilityIssue> Issues => issues.AsReadOnly();
    public bool HasIssues => issues.Count != 0;

    internal void AddDependency(AssemblyDefinition requester, AssemblyNameReference requested, AssemblyDefinition? supplied, string? path)
        => dependencies.Add(new(requester.Name.FullName, requested.FullName, supplied?.Name.FullName, path));
    internal void AddMethod(MethodDefinition method, bool callable) =>
        methods.Add(new(method.FullName, callable) { IsStatic = method.IsStatic });
    internal void AddIssue(string source, string message) => issues.Add(new(source, message));
}

public sealed partial class IlSession
{
    /// <summary>Inspects dependencies and statically reachable calls without invoking guest code.</summary>
    public static IlCompatibilityReport Inspect(IlPackage package, IlSessionOptions? options = null, params IlPackage[] libraries)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(libraries);
        foreach (var library in libraries) ArgumentNullException.ThrowIfNull(library);
        var report = new IlCompatibilityReport();
        using var vm = CreateVm(options ?? new(), package, null);
        try
        {
            var assembly = vm.Open(package, libraries, report);
            foreach (var module in assembly.Modules)
            foreach (var type in module.GetTypes())
            foreach (var method in type.Methods)
            {
                if (!method.IsPublic || method.IsStatic && method.IsConstructor) continue;
                bool callable = false;
                try
                {
                    var result = method.IsStatic ? AsyncResultType(method.ReturnType) ?? method.ReturnType : method.ReturnType;
                    callable = method.HasBody && !method.HasGenericParameters && !type.HasGenericParameters &&
                        method.CallingConvention == MethodCallingConvention.Default &&
                        (method.IsStatic || type.IsClass && !type.IsValueType && !type.IsAbstract &&
                            type.BaseType?.FullName != "System.MulticastDelegate") &&
                        (Matches(vm, result, typeof(void)) || CanExpose(vm, result)) &&
                        method.Parameters.All(p => CanExpose(vm, p.ParameterType));
                    if (callable) vm.CheckReachableMethods([method], report);
                }
                catch (Exception error) when (InspectionError(error)) { report.AddIssue(method.FullName, error.Message); }
                report.AddMethod(method, callable);
            }
        }
        catch (Exception error) when (InspectionError(error)) { report.AddIssue(package.EntryPoint, error.Message); }
        return report;
    }

    private static bool CanExpose(ManagedVm vm, TypeReference type) =>
        BoundaryTypes.Any(t => Matches(vm, type, t)) || EnumDefinition(vm, type) != null;
    private static bool InspectionError(Exception error) =>
        error is VmFaultException or VmLimitException or InvalidDataException or BadImageFormatException or IOException
            or NotSupportedException or ArgumentException or OverflowException;
}
