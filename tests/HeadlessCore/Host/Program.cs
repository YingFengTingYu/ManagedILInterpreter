using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using ManagedILInterpreter;

var implementation = typeof(IlSession).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
if (implementation != (args[3] == "netstandard2.0" ? ".NETStandard,Version=v2.0" : ".NETCoreApp,Version=v10.0"))
    throw new InvalidOperationException($"Expected {args[3]}, loaded {implementation}");
Console.WriteLine($"Interpreter {implementation} on {Environment.Version}");
var root = args[0];
var files = Directory.GetFiles(root, "*.dll").ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes);
foreach (var (name, bytes) in files)
    if (!bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name))))
        throw new InvalidDataException($"CLR and guest binaries differ for {name}");
files["HeadlessGuest.dll"] = File.ReadAllBytes(typeof(CoreProbe).Assembly.Location);
var selected = args[1];
var ticks = int.Parse(args[2]);
var cases = new[] { "guards", "address", "binary", "vector", "drop", "tracks", "race" };
if (selected != "all" && !cases.Contains(selected)) throw new ArgumentException("Unknown case");
var errors = 0;
foreach (var test in cases.Where(t => selected == "all" || t == selected))
{
    long instructions = 0;
    var clr = new Stopwatch();
    var il = new Stopwatch();
    string stage = "load";
    var detail = "";
    using var vm = IlSession.Load(new IlSessionOptions {
        ValidateOnDemand = test is "guards" or "tracks" or "race",
#if MANAGED_CORELIB
        FillRandomBytes = data => System.Security.Cryptography.RandomNumberGenerator.Fill(data.Span),
#endif
    },
        new IlPackage("HeadlessGuest.dll", files), new IlLimits(100_000_000, TimeSpan.FromMinutes(2)));
    object Check(string name, params object[] values)
    {
        var method = typeof(CoreProbe).GetMethod(name);
        var types = method.GetParameters().Select(p => p.ParameterType).ToArray();
        stage = "CLR " + name;
        var directStart = clr.Elapsed;
        var guestStart = il.Elapsed;
        clr.Start();
        var expected = method.Invoke(null, values);
        clr.Stop();
        stage = "IL " + name;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        il.Start();
        var actual = vm.InvokeStatic(nameof(CoreProbe), name, method.ReturnType, types, values);
        il.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        instructions += vm.LastInstructionCount;
        if (expected is byte[] a && actual is byte[] b ? !a.SequenceEqual(b) : !Equals(expected, actual))
            throw new Exception($"expected {Show(expected)}, actual {Show(actual)}");
        if (test == "race" && name is nameof(CoreProbe.LoadTracks) or nameof(CoreProbe.Start) or nameof(CoreProbe.Tick))
            Console.WriteLine($"  {name} {detail} {actual:X8} CLR={(clr.Elapsed - directStart).TotalMilliseconds:F2}ms IL={(il.Elapsed - guestStart).TotalMilliseconds:F2}ms instructions={vm.LastInstructionCount} allocated={allocated}");
        return actual;
    }
    byte[] Level(int i) => File.ReadAllBytes(Path.Combine(root, "levels", $"{i:D2}.xml"));
    try
    {
        switch (test)
        {
            case "guards":
                Check(nameof(CoreProbe.Collections));
                Check(nameof(CoreProbe.OptionalRead), false);
                stage = "denied read";
                try
                {
                    vm.InvokeStatic(nameof(CoreProbe), nameof(CoreProbe.OptionalRead), typeof(int), [typeof(bool)], true);
                    throw new Exception("Guest read without filesystem permission succeeded");
                }
                catch (Exception denied) when (denied.Message.Contains("virtual package filesystem") ||
                    denied.Message.Contains("Unavailable framework call 'System.String System.IO.File::ReadAllText"))
                {
                    detail = "cold branch OK, file access denied";
                }
                break;
            case "address": detail = (string)Check(nameof(CoreProbe.Address), "flipside:Level01"); break;
            case "binary": detail = $"{((byte[])Check(nameof(CoreProbe.Binary), Level(1))).Length} bytes"; break;
            case "vector":
                foreach (var (x, y) in new[] { (3, 4), (-7, 5), (12, -2) }) Check(nameof(CoreProbe.Vector), x, y);
                break;
            case "drop":
                Check(nameof(CoreProbe.Drop));
                var contact = false;
                for (int i = 1; i <= 120; i++)
                {
                    detail = $"step={i}";
                    var state = (byte[])Check(nameof(CoreProbe.Step));
                    contact |= state[64] != 0;
                }
                if (!contact) throw new Exception("No contact");
                break;
            case "tracks":
            case "race":
                for (int i = 0; i < 16; i++) Check(nameof(CoreProbe.Supply), i, Level(i));
                Check(nameof(CoreProbe.LoadTracks));
                detail = "16 levels";
                if (test == "tracks") break;
                var inputs = File.ReadAllBytes(Path.Combine(root, "track1-dual.inputs"));
                if (ticks < 0 || ticks > inputs.Length / 2) throw new ArgumentOutOfRangeException(nameof(ticks));
                uint sum = (uint)Check(nameof(CoreProbe.Start));
                for (int i = 0; i < ticks; i++)
                {
                    detail = $"tick={i + 1}";
                    sum = (uint)Check(nameof(CoreProbe.Tick), inputs[2 * i], inputs[2 * i + 1]);
                }
                detail = $"ticks={ticks} checksum={sum:X8}";
                Check(nameof(CoreProbe.Finish));
                if (ticks == 2660 && sum != 0x239D3D68u) throw new Exception("Unexpected replay checksum");
                break;
        }
        Console.WriteLine($"PASS {test} {detail} CLR={clr.Elapsed.TotalMilliseconds:F2}ms IL={il.Elapsed.TotalMilliseconds:F2}ms instructions={instructions}");
    }
    catch (Exception ex)
    {
        errors++;
        Console.Error.WriteLine($"FAIL {test} {detail} {stage} ({vm.LastInstructionCount}) {ex.GetBaseException().Message}");
        Console.Error.WriteLine(IlSession.GetGuestStackTrace(ex) ?? ex.StackTrace?.Split('\n')[0]);
    }
}
return errors == 0 ? 0 : 1;

static string Show(object value) => value is byte[] data ? Convert.ToHexString(data) : value?.ToString() ?? "<null>";
