using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args is ["--generated-source", var baselinePath, var generated])
{
    var reference = Snapshot(baselinePath)
        .Where(row => row.StartsWith("dispatch ", StringComparison.Ordinal) || row.StartsWith("member ", StringComparison.Ordinal))
        .ToHashSet(StringComparer.Ordinal);
    var candidateSource = SourceScalarSnapshot(generated);
    var missingSource = reference.Except(candidateSource).Order(StringComparer.Ordinal).ToArray();
    var addedSource = candidateSource.Except(reference).Order(StringComparer.Ordinal).ToArray();
    foreach (string row in missingSource) Console.WriteLine("- " + row);
    foreach (string row in addedSource) Console.WriteLine("+ " + row);
    Console.WriteLine($"Generated scalar source: baseline {reference.Count}; candidate {candidateSource.Count}; missing {missingSource.Length}; added {addedSource.Length}.");
    return missingSource.Length == 0 && addedSource.Length == 0 ? 0 : 1;
}

if (args.Length is not (1 or 2))
{
    Console.Error.WriteLine("Usage: SurfaceAudit <baseline.dll> [candidate.dll] | --generated-source <baseline.dll> <ScalarBindings.g.cs>");
    return 2;
}

var baseline = Snapshot(args[0]);
if (args.Length == 1)
{
    foreach (var row in baseline.Order(StringComparer.Ordinal))
        Console.WriteLine(row);
    return 0;
}
var candidate = Snapshot(args[1]);
var missing = baseline.Except(candidate).Order(StringComparer.Ordinal).ToArray();
var added = candidate.Except(baseline).Order(StringComparer.Ordinal).ToArray();
foreach (var line in missing) Console.WriteLine("- " + line);
foreach (var line in added) Console.WriteLine("+ " + line);
Console.WriteLine($"Baseline: {baseline.Count}; candidate: {candidate.Count}; missing: {missing.Length}; added: {added.Length}");
return missing.Length == 0 && added.Length == 0 ? 0 : 1;

static HashSet<string> SourceScalarSnapshot(string sourcePath)
{
    string source = File.ReadAllText(sourcePath).Replace("\r\n", "\n", StringComparison.Ordinal);
    const string rowsBegin = "GeneratedMemberRows(string owner) => owner switch {";
    int firstRow = source.IndexOf(rowsBegin, StringComparison.Ordinal);
    if (firstRow < 0) throw new InvalidDataException("Generated member rows not found.");
    int firstCase = source.IndexOf("    private static bool BindSystem", firstRow, StringComparison.Ordinal);
    if (firstCase < 0) throw new InvalidDataException("Generated scalar binder not found.");
    var result = new HashSet<string>(StringComparer.Ordinal);
    foreach (string raw in source[firstRow..firstCase].Split('\n'))
    {
        string row = raw.Trim();
        int separator = row.IndexOf(" => ", StringComparison.Ordinal);
        if (!row.StartsWith("\"", StringComparison.Ordinal) || separator < 0 || !row.EndsWith(",", StringComparison.Ordinal))
            continue;
        string owner = JsonSerializer.Deserialize<string>(row[..separator])!;
        string value = JsonSerializer.Deserialize<string>(row[(separator + 4)..^1])!;
        foreach (string entry in value.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            result.Add("member " + owner + " " + entry);
    }
    foreach (string raw in source[firstCase..].Split('\n'))
    {
        string row = raw.TrimStart();
        int separator = row.IndexOf(" when ", StringComparison.Ordinal);
        if (row.StartsWith("case \"", StringComparison.Ordinal) && separator >= 0)
            result.Add("dispatch " + JsonSerializer.Deserialize<string>(row[5..separator]));
    }
    return result;
}

static HashSet<string> Snapshot(string path)
{
    var result = new HashSet<string>(StringComparer.Ordinal);
    path = Path.GetFullPath(path);
    using var mod = ModuleDefinition.ReadModule(path);
    var loader = new AuditLoadContext(path);
    try
    {
        var runtime = loader.LoadFromAssemblyPath(path);
        const string bclName = "ManagedILInterpreter.ManagedBcl";
        const string vmName = "ManagedILInterpreter.ManagedVm";
        var bcl = runtime.GetType(bclName, throwOnError: true)!;
        var vm = runtime.GetType(vmName, throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var owners = ((string Name, bool ValueType)[])bcl.GetField("GeneratedOwners", flags)!.GetValue(null)!;
        var memberRows = bcl.GetMethod("GeneratedMemberRows", flags)!;
        foreach (var (name, valueType) in owners)
        {
            Add($"owner {name} {(valueType ? "value" : "reference")}");
            var rows = ((string)memberRows.Invoke(null, [name])!).Split('\n');
            foreach (var row in rows) Add($"member {name} {row}");
            var bind = mod.GetType(bclName).Methods.Single(m => m.Name == "Bind" + name.Replace(".", ""));
            var keys = Strings(bind).Where(s => s.Contains(" " + name + "::", StringComparison.Ordinal)).ToArray();
            if (keys.Length != rows.Length)
                throw new InvalidOperationException($"{name}: {keys.Length} dispatch keys for {rows.Length} rows");
            foreach (var key in keys) Add($"dispatch {key}");
        }

        var vmDef = mod.GetType(vmName);
        var known = vm.GetMethod("KnownInterfaceName", flags)!;
        foreach (var name in Strings(vmDef.Methods.Single(m => m.Name == known.Name)).Distinct())
            if ((bool)known.Invoke(null, [name])!)
                Add($"known {name}");

        var scalar = vm.GetMethod("ScalarInterfaces", flags)!;
        using var context = ModuleDefinition.CreateModule("SurfaceAudit", ModuleKind.Dll);
        foreach (var owner in Strings(vmDef.Methods.Single(m => m.Name == scalar.Name)).Concat(owners.Select(x => x.Name)).Distinct())
        {
            int dot = owner.LastIndexOf('.');
            if (dot <= 0 || owner.Contains('`'))
                continue;
            var reference = new TypeReference(owner[..dot], owner[(dot + 1)..], context, context.TypeSystem.CoreLibrary);
            if (scalar.Invoke(null, [reference]) is not TypeReference[] descriptors)
                continue;
            Add($"shape {owner}");
            foreach (var descriptor in descriptors)
                Add($"interface {owner} {descriptor.FullName}");
        }
    }
    finally { loader.Unload(); }
    return result;

    void Add(string row)
    {
        if (!result.Add(row))
            throw new InvalidOperationException($"Duplicate audit row: {row}");
    }
}
static IEnumerable<string> Strings(MethodDefinition m) =>
    m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr).Select(i => (string)i.Operand);

sealed class AuditLoadContext(string path) : AssemblyLoadContext(isCollectible: true)
{
    private readonly AssemblyDependencyResolver resolver = new(path);
    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name == "Mono.Cecil") return typeof(ModuleDefinition).Assembly;
        var local = resolver.ResolveAssemblyToPath(name);
        return local is null ? null : LoadFromAssemblyPath(local);
    }
}
