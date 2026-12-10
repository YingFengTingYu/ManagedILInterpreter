using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedILInterpreter;

if (args is not [var guestDirectory, "managed" or "native"])
    throw new ArgumentException("Pass the guest directory and host mode.");

bool native = args[1] == "native";
if (native == RuntimeFeature.IsDynamicCodeSupported ||
    native && RuntimeInformation.ProcessArchitecture != Architecture.X64)
    throw new InvalidOperationException("Unexpected runtime for this verification.");

const string owner = "Demo.Calculator";
var files = new Dictionary<string, byte[]>
{
    ["Guest.dll"] = File.ReadAllBytes(Path.Combine(guestDirectory, "Guest.dll")),
    ["lib/Arithmetic.dll"] = File.ReadAllBytes(Path.Combine(guestDirectory, "Arithmetic.dll"))
};
var report = IlSession.Inspect(new IlPackage("Guest.dll", files));
if (!report.Dependencies.Any(d => d.Requested.StartsWith("Arithmetic,") && d.PackagePath == "lib/Arithmetic.dll") ||
    !report.Methods.Any(m => m.Callable && m.Signature.Contains("::Add(")) ||
    !report.Methods.Any(m => m.Callable && m.Signature.Contains("::AddAsync(")) ||
    !report.Issues.Any(i => i.Source.Contains("::HostFile(") && i.Message.Contains("ReadAllText")))
    throw new InvalidOperationException("The compatibility report missed a dependency, entry point or unavailable call.");
var schedulerOptions = new IlSessionOptions { FillRandomBytes = memory => System.Security.Cryptography.RandomNumberGenerator.Fill(memory.Span) };
using var first = IlSession.Load(schedulerOptions, new IlPackage("Guest.dll", files));
using var second = IlSession.Load("Guest.dll", files);
Equal(42, await first.InvokeStaticAsync(owner, "AddAsync", typeof(int), [typeof(int), typeof(int)], [40, 2]));
Equal(42, await first.InvokeStaticAsync(owner, "TimedFactory", typeof(int), [typeof(int)], [41]));
byte[] buffer = [40];
var copied = (byte[])first.InvokeStatic(owner, "Bytes", typeof(byte[]), [typeof(byte[]), typeof(byte[])], buffer, buffer)!;
Equal((byte)41, copied[0]);
Equal((byte)40, buffer[0]);
Equal(null, first.InvokeStatic(owner, "Bytes", typeof(byte[]), [typeof(byte[]), typeof(byte[])], null, null));
Equal(1.5m, first.InvokeStatic(owner, "Price", typeof(decimal), [typeof(decimal)], 1.25m));
Equal(DayOfWeek.Friday, first.InvokeStatic(owner, "Day", typeof(DayOfWeek), [typeof(DayOfWeek)], DayOfWeek.Friday));
Equal(PrivateLibrary.Flag.High, first.InvokeStatic(owner, "Flag", typeof(PrivateLibrary.Flag), [typeof(PrivateLibrary.Flag)], PrivateLibrary.Flag.High));
using var counter = first.CreateInstance("Demo.Counter", [typeof(int)], 7);
Equal(10, counter.Invoke("Increment", typeof(int), [typeof(int)], 3));
Equal(12, counter.Invoke("Increment", typeof(int), [typeof(int)], 2));
counter.Dispose();
Expect<ObjectDisposedException>(() => counter.Invoke("Increment", typeof(int), [typeof(int)], 1));
int result = (int)first.InvokeStatic(owner, "Add", typeof(int), [typeof(int), typeof(int)], 20, 22)!;
Equal(42, result);
Equal("abc", first.InvokeStatic(owner, "Add", typeof(string), [typeof(string), typeof(string)], null, "abc"));
Equal(1, Next(first));
Equal(2, Next(first));
Equal(1, Next(second));
Equal(null, first.InvokeStatic(owner, "Reset", typeof(void), []));
Equal(1, Next(first));
Equal(2, Next(second));
Expect<MissingMethodException>(() => first.InvokeStatic(owner, "Add", typeof(long), [typeof(int), typeof(int)], 20, 22));
Expect<ArgumentException>(() => first.InvokeStatic(owner, "Next", typeof(int), [], new object()));
var package = new IlPackage("Guest.dll", files);
using (var active = IlSession.Load(package))
{
    using var live = active.CreateInstance("Demo.Counter", [typeof(int)], 10);
    Equal(1, Next(active));
    var incomplete = new IlPackage("Guest.dll", new Dictionary<string, byte[]> { ["Guest.dll"] = files["Guest.dll"] });
    Expect<Exception>(() => active.Replace(incomplete, owner, "Next", typeof(int), [], []), "Missing package dependency");
    Expect<MissingMethodException>(() => active.Replace(package, owner, "Missing", typeof(int), [], []));
    Expect<Exception>(() => active.Replace(package, "Demo.BrokenInitializer", "Probe", typeof(int), [], []));
    Expect<InvalidOperationException>(() => active.Replace(package, owner, "Next", typeof(int), [], [], _ => false), "acceptance");
    Equal(2, Next(active));
    Equal(14, live.Invoke("Increment", typeof(int), [typeof(int)], 4));
    Equal(1, active.Replace(package, owner, "Next", typeof(int), [], [], value => Equals(value, 1)));
    Expect<ObjectDisposedException>(() => live.Invoke("Increment", typeof(int), [typeof(int)], 1));
    Equal(2, Next(active));
    Expect<InvalidOperationException>(() => active.Replace(package, owner, "Next", typeof(int), [], [], value =>
    {
        active.Replace(package, owner, "Reset", typeof(void), [], []);
        return true;
    }), "during validation");
    Equal(1, Next(active));
}
using var limited = IlSession.Load("Guest.dll", files, new IlLimits(1000, TimeSpan.FromSeconds(5)));
Expect<Exception>(() => limited.InvokeStatic(owner, "SumThrough", typeof(int), [typeof(int)], 1000), "1000 instructions");
second.Dispose();
Expect<ObjectDisposedException>(() => Next(second));
files.Remove("lib/Arithmetic.dll");
var missing = IlSession.Inspect(new IlPackage("Guest.dll", files));
if (!missing.HasIssues || !missing.Dependencies.Any(d => d.Supplied == null && d.Requested.StartsWith("Arithmetic,")))
    throw new InvalidOperationException("The report missed the unresolved private dependency.");
Expect<Exception>(() => IlSession.Load("Guest.dll", files).Dispose(), "Missing package dependency");

Console.WriteLine($"{args[1]} {RuntimeInformation.ProcessArchitecture}, dynamic code {RuntimeFeature.IsDynamicCodeSupported}, Add(20, 22) = {result}");
Console.WriteLine("Verified private dependency, overloads, void, isolated statics, limits, invalid signatures and disposal.");

static object? Next(IlSession session) => session.InvokeStatic(owner, "Next", typeof(int), []);
static void Equal(object? expected, object? actual)
{
    if (!Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}
static void Expect<T>(Action action, string? message = null) where T : Exception
{
    try { action(); }
    catch (T error) when (message == null || error.Message.Contains(message, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name} containing '{message}'.");
}
