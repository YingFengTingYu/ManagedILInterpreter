using ManagedILInterpreter;
using Mono.Cecil;

if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--extended")
    throw new ArgumentException("Pass the smoke and probes directories, with --extended for newly compiled probes.");
var smokeDir = args[0];
var probesDir = args[1];
int failed = 0;
var events = new List<IlExecutionTrace>();
IlSession Open(string entry, string path, params string[] dependencies) =>
    IlSession.Load(new IlSessionOptions { Trace = events.Add }, new IlPackage(entry,
        dependencies.Append(entry).ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(path, name)))),
        new IlLimits(5_000_000, TimeSpan.FromSeconds(15)));

void Check(string label, Func<object?> invoke, object? expected, string? requiredIL = null)
{
    events.Clear();
    try
    {
        var result = invoke();
        if (!Equals(expected, result)) throw new Exception($"Expected {expected}, received {result}");
        if (requiredIL != null && !events.Any(e => e.Kind == IlExecutionKind.FrameworkIL && e.Member.Contains(requiredIL)))
            throw new Exception($"Missing IL trace for {requiredIL}");
        Console.WriteLine($"PASS {label}  IL={events.Count(e => e.Kind == IlExecutionKind.FrameworkIL)}  bindings={events.Count(e => e.Kind == IlExecutionKind.RuntimeBinding)}");
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"FAIL {label}  {e.GetBaseException().Message}\n{IlSession.GetGuestStackTrace(e)?.Split('\n').FirstOrDefault()}");
        if (Environment.GetEnvironmentVariable("BCL_TRACE") != null)
            Console.WriteLine($"{string.Join('\n', events.TakeLast(48))}\n{IlSession.GetGuestStackTrace(e)}\n{e}");
    }
}

using var smoke = Open("Guest.dll", smokeDir, "Arithmetic.dll");
using var probe = Open("Probes.dll", probesDir);
const string calculator = "Demo.Calculator", owner = "OriginalBcl.Probe";
object? Run(string name, Type result, params object[] values) =>
    probe.InvokeStatic(owner, name, result, values.Select(v => v.GetType()).ToArray(), values);
Check("cross-assembly", () => smoke.InvokeStatic(calculator, "Add", typeof(int), [typeof(int), typeof(int)], 17, 25), 42);
Check("static fields", () => smoke.InvokeStatic(calculator, "Next", typeof(int), []), 1);
Check("string", () => Run("Text", typeof(string), "ab", "cd"), "abcd", "System.String::Concat");
Check("numeric", () => Run("Numeric", typeof(int), -21), 17, "System.Math::Clamp");
Check("list and interface", () => Run("Collections", typeof(int)), 22, "List`1::Add");
Check("dictionary", () => Run("Dictionary", typeof(int)), 19, "Dictionary`2::");
Check("stack", () => Run("Stack", typeof(int)), 42, "Stack`1::Pop");
Check("exceptions", () => Run("Exceptions", typeof(int), -1), 8, "System.Exception::get_Message");
Check("delegate", () => Run("Delegate", typeof(int), 21), 42);
Check("reflection identity", () => Run("Reflection", typeof(bool)), true, "System.Type::op_Equality");
Check("reflection name", () => Run("TypeName", typeof(string)), "List`1", "System.RuntimeType::get_Name");
object? Await(IlSession session, string type, string name, Type[] signature, object?[] values)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    return session.InvokeStaticAsync(type, name, typeof(int), signature, values, timeout.Token).GetAwaiter().GetResult();
}
Check("async completed", () => Await(probe, owner, "Completed", [typeof(int)], [41]), 42);
Check("queued async without entropy grant", () =>
{
    try { Await(smoke, calculator, "AddAsync", [typeof(int), typeof(int)], [21, 21]); }
    catch (Exception) when (events.Any(e => e.Kind == IlExecutionKind.Denied && e.Member.Contains("BCryptGenRandom"))) { return true; }
    return false;
}, true);
using var worker = IlSession.Load(new IlSessionOptions { Trace = events.Add,
    FillRandomBytes = memory => System.Security.Cryptography.RandomNumberGenerator.Fill(memory.Span) },
    new IlPackage("Guest.dll", new[] { "Guest.dll", "Arithmetic.dll" }.ToDictionary(name => name,
        name => File.ReadAllBytes(Path.Combine(smokeDir, name)))), new IlLimits(5_000_000, TimeSpan.FromSeconds(15)));
Check("async scheduled with entropy grant", () => Await(worker, calculator, "AddAsync", [typeof(int), typeof(int)], [21, 21]), 42);
Check("async timer with entropy grant", () => Await(worker, calculator, "TimedFactory", [typeof(int)], [41]), 42);

Check("array alias and copy", () =>
{
    byte[] source = [40];
    var output = (byte[])smoke.InvokeStatic(calculator, "Bytes", typeof(byte[]), [typeof(byte[]), typeof(byte[])], source, source)!;
    return source[0] == 40 && output[0] == 41;
}, true);
Check("decimal", () => smoke.InvokeStatic(calculator, "Price", typeof(decimal), [typeof(decimal)], 1.25m), 1.5m);
Check("framework enum", () => smoke.InvokeStatic(calculator, "Day", typeof(DayOfWeek), [typeof(DayOfWeek)], DayOfWeek.Friday), DayOfWeek.Friday);
Check("resolved framework identity", () =>
{
    var report = IlSession.Inspect(ProbePackage());
    return report.Dependencies.Any(edge => edge.Requested.StartsWith("System.Runtime,") &&
        edge.Supplied?.StartsWith("System.Runtime, Version=11.0.0.0,") == true && edge.PackagePath == "framework/System.Runtime.dll");
}, true);
Check("budget", () =>
{
    using var limited = IlSession.Load("Guest.dll", new[] { "Guest.dll", "Arithmetic.dll" }.ToDictionary(name => name,
        name => File.ReadAllBytes(Path.Combine(smokeDir, name))), new IlLimits(1000, TimeSpan.FromSeconds(5)));
    try { limited.InvokeStatic(calculator, "SumThrough", typeof(int), [typeof(int)], 1000); }
    catch (Exception e) when (e.Message.Contains("1000 instructions")) { return true; }
    return false;
}, true);
Check("replace and invalidate handle", () =>
{
    var package = new IlPackage("Guest.dll", new[] { "Guest.dll", "Arithmetic.dll" }.ToDictionary(name => name,
        name => File.ReadAllBytes(Path.Combine(smokeDir, name))));
    using var session = IlSession.Load(package);
    using var old = session.CreateInstance("Demo.Counter", [typeof(int)], 10);
    try { session.Replace(package, calculator, "Missing", typeof(int), [], []); } catch (MissingMethodException) { }
    if (!Equals(old.Invoke("Increment", typeof(int), [typeof(int)], 2), 12)) return false;
    if (!Equals(session.Replace(package, calculator, "Next", typeof(int), [], []), 1)) return false;
    try { old.Invoke("Increment", typeof(int), [typeof(int)], 1); }
    catch (ObjectDisposedException) { return true; }
    return false;
}, true);
Check("object handle", () =>
{
    using var counter = smoke.CreateInstance("Demo.Counter", [typeof(int)], 7);
    return counter.Invoke("Increment", typeof(int), [typeof(int)], 5);
}, 12);
Check("isolated statics", () =>
{
    using var other = Open("Guest.dll", smokeDir, "Arithmetic.dll");
    return other.InvokeStatic(calculator, "Next", typeof(int), []);
}, 1);

IlPackage ProbePackage() => new("Probes.dll", new Dictionary<string, byte[]> {
    ["Probes.dll"] = File.ReadAllBytes(Path.Combine(probesDir, "Probes.dll")) });
foreach (bool granted in new[] { false, true })
{
    Check(granted ? "authorized host query" : "host query denied", () =>
    {
        int calls = 0;
        using var session = IlSession.Load(new IlSessionOptions {
            SystemInformation = granted, Trace = events.Add, ProcessorCountProvider = () => { calls++; return 7; }
        }, ProbePackage());
        try
        {
            var count = session.InvokeStatic(owner, "Processors", typeof(int), []);
            return granted && calls == 1 && Equals(count, 7) && events.Any(e => e.Kind == IlExecutionKind.RuntimeBinding &&
                e.Member.Contains("System.Environment::GetProcessorCount"));
        }
        catch (Exception) when (!granted && calls == 0 && events.Any(e => e.Kind == IlExecutionKind.Denied &&
            e.Member.Contains("System.Environment::GetProcessorCount"))) { return true; }
    }, true);
}

void CheckInvalid(string label, Action<AssemblyDefinition> change, string diagnostic)
{
    Check(label, () =>
    {
        using var source = File.OpenRead(Path.Combine(smokeDir, "Guest.dll"));
        using var definition = AssemblyDefinition.ReadAssembly(source);
        change(definition);
        using var modified = new MemoryStream();
        definition.Write(modified);
        try
        {
            using var session = IlSession.Load("Guest.dll", new Dictionary<string, byte[]> {
                ["Guest.dll"] = modified.ToArray(), ["Arithmetic.dll"] = File.ReadAllBytes(Path.Combine(smokeDir, "Arithmetic.dll"))
            });
            session.InvokeStatic(calculator, "Add", typeof(int), [typeof(int), typeof(int)], 1, 1);
            return false;
        }
        catch (Exception e) when (e.ToString().Contains(diagnostic, StringComparison.OrdinalIgnoreCase)) { return true; }
    }, true);
}
CheckInvalid("reserved framework name", a => a.Name.Name = "System.Collections", "reserved assembly name");
CheckInvalid("private dependency version", a => a.MainModule.AssemblyReferences.Single(r => r.Name == "Arithmetic").Version = new Version(99, 0, 0, 0), "Arithmetic, Version=99.0.0.0");
CheckInvalid("unmapped framework version", a => a.MainModule.AssemblyReferences.Single(r => r.Name == "System.Runtime").Version = new Version(99, 0, 0, 0), "System.Runtime, Version=99.0.0.0");
CheckInvalid("guest native import", a =>
{
    var type = a.MainModule.GetType(calculator);
    var method = type.Methods.Single(m => m.Name == "Add" && m.ReturnType.MetadataType == MetadataType.Int32);
    var native = new MethodDefinition("Native", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.PInvokeImpl,
        a.MainModule.TypeSystem.Int32);
    var library = new ModuleReference("unregistered-guest-library");
    a.MainModule.ModuleReferences.Add(library);
    native.PInvokeInfo = new PInvokeInfo(PInvokeAttributes.CallConvWinapi, "Native", library);
    type.Methods.Add(native);
    method.Body.Instructions.Clear();
    var il = method.Body.GetILProcessor();
    il.Emit(Mono.Cecil.Cil.OpCodes.Call, native);
    il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
}, "guest native imports are disabled");
CheckInvalid("missing member", a => a.MainModule.GetMemberReferences().Single(m => m.Name == "Sum" && m.DeclaringType.Name == "Operations").Name = "MissingSum", "MissingSum");

string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
File.WriteAllText(path, "sentinel");
try
{
    Check("file write blocked", () =>
    {
        try { Run("Write", typeof(void), path); }
        catch (Exception) when (events.Any(e => e.Kind is IlExecutionKind.Unimplemented or IlExecutionKind.Denied))
        {
            var refusal = events.Last(e => e.Kind is IlExecutionKind.Unimplemented or IlExecutionKind.Denied);
            Console.WriteLine($"  {refusal.Kind} {refusal.Member} ({refusal.Detail})");
            if (!events.Any(e => e.Kind == IlExecutionKind.FrameworkIL && e.Member.Contains("System.IO.File::WriteAllText")) ||
                !(refusal.Member.Contains("GetFullPathNameW") || refusal.Detail?.Contains("file", StringComparison.OrdinalIgnoreCase) == true))
                throw new Exception("The file probe failed outside the tested I/O path.");
            return File.ReadAllText(path);
        }
        throw new Exception("Expected an explicit refusal");
    }, "sentinel");
}
finally { File.Delete(path); }
if (args.Length == 3)
{
    Check("composite number formatting", () => Run("CompositeFormat", typeof(string)), "000 / -007", "System.String::FormatHelper");
    Check("named reflection and constructed strings", () => Run("NamedReflection", typeof(bool), "Calc"), true,
        "System.RuntimeType::GetMember");
    Check("missing member on a cold reflection cache", () =>
    {
        var result = Run("AbsentNumericMember", typeof(int), "NoSuchIntegerMember");
        if (events.Any(e => e.Kind == IlExecutionKind.RuntimeBinding && e.Member.Contains("::GetNextIntroducedMethod(")))
            throw new Exception("Reflection enumerated nonmatching methods during an exact-name lookup.");
        return result;
    }, 0, "System.RuntimeType::GetMember");
    Check("array contains compares reference elements with their virtual equality", () =>
        Run("ObjectArrayContains", typeof(bool), "bit_length"), true, "System.SZArrayHelper::Contains");
    Check("reflection memoization preserves reflection results and array identity", () =>
    {
        var result = Run("RepeatedReflection", typeof(bool), "NeverDeclaredByInt32");
        foreach (string name in new[] { "System.RuntimeType::GetMember(", "System.RuntimeType::GetNestedTypes(", "System.String::GetNonRandomizedHashCode()" })
        {
            if (!events.Any(e => e.Kind == IlExecutionKind.FrameworkCacheHit && e.Member.Contains(name)))
                throw new Exception($"Missing framework cache hit for {name}");
        }
        return result;
    }, true, "System.RuntimeType::GetMember");
    Check("distinct absent interface names share the empty result by query shape", () =>
    {
        var result = Run("FrameworkInterfaceReflection", typeof(bool));
        const string member = "System.RuntimeType::GetMember(System.String,System.Reflection.MemberTypes,System.Reflection.BindingFlags)";
        if (events.Count(e => e.Kind == IlExecutionKind.FrameworkCacheHit && e.Member.Contains(member)) != 2)
            throw new Exception("Expected a cache hit for each of the two distinct-name misses.");
        return result;
    }, true, "System.RuntimeType::GetMember");
    Check("64-bit guest native integer", () => Run("NativeWord", typeof(long)), 0x11223344L);
    Check("default value hashing", () =>
    {
        using var hashes = IlSession.Load(new IlSessionOptions
        {
            FillRandomBytes = memory => System.Security.Cryptography.RandomNumberGenerator.Fill(memory.Span),
            Trace = events.Add
        }, ProbePackage());
        return hashes.InvokeStatic(owner, "DefaultValueHash", typeof(bool), []);
    }, true, "System.ValueType::GetHashCode");
    Check("boxed and direct struct constructors", () => Run("ActivateValues", typeof(int)), 42, "System.Activator::CreateInstance");
    var files = new Dictionary<string, byte[]>
    {
        ["Probes.dll"] = File.ReadAllBytes(Path.Combine(probesDir, "Probes.dll")),
        ["data/sample.txt"] = "embedded"u8.ToArray(),
        ["data/excluded.bin"] = [0]
    };
    using var session = IlSession.Load(new IlSessionOptions { PackageFileSystem = true, Trace = events.Add },
        new IlPackage("Probes.dll", files));
    object? Read() => session.InvokeStatic(owner, "ReadPackage", typeof(string), []);
    Check("virtual package read and enumeration", Read, "embedded", "System.IO.File::ReadAllText");
    Check("virtual file writes are unimplemented", () =>
    {
        try { session.InvokeStatic(owner, "Write", typeof(void), [typeof(string)], "data/sample.txt"); }
        catch (Exception) when (events.Any(e => e.Kind == IlExecutionKind.Unimplemented &&
            e.Member.Contains("CreateFilePrivate") && e.Detail?.Contains("read-only virtual file") == true))
        {
            return Read();
        }
        throw new Exception("Expected an unimplemented virtual write backend.");
    }, "embedded", "System.IO.File::WriteAllText");
}
Console.WriteLine($"Failed checks: {failed}");
return failed == 0 ? 0 : 1;
