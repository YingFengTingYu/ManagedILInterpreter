using ManagedILInterpreter;
using System.Reflection;
using System.Runtime.Versioning;

// The desktop CLR only sees the interpreter. Even CoreProbe is a .NET 10 guest.
if (typeof(IlSession).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName != ".NETStandard,Version=v2.0")
    throw new InvalidOperationException("Expected the .NET Standard 2.0 interpreter");
if (args.Length != 2) throw new ArgumentException("Pass the snapshot directory and HeadlessGuest.dll");
var files = Directory.GetFiles(args[0], "*.dll").ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes);
files["HeadlessGuest.dll"] = File.ReadAllBytes(args[1]);
var inputs = File.ReadAllBytes(Path.Combine(args[0], "track1-dual.inputs"));
using var vm = IlSession.Load(new IlSessionOptions { ValidateOnDemand = true },
    new IlPackage("HeadlessGuest.dll", files), new IlLimits(100_000_000, TimeSpan.FromMinutes(2)));

void Check(int tick, uint actual, uint expected)
{
    if (actual != expected) throw new Exception($"Tick {tick} expected {expected:X8}, got {actual:X8}");
    Console.WriteLine($"Tick {tick} {actual:X8} instructions={vm.LastInstructionCount}");
}
try
{
    for (int i = 0; i < 16; i++)
        vm.InvokeStatic("CoreProbe", "Supply", typeof(void), [typeof(int), typeof(byte[])],
            i, File.ReadAllBytes(Path.Combine(args[0], "levels", $"{i:D2}.xml")));
    vm.InvokeStatic("CoreProbe", "LoadTracks", typeof(void), Type.EmptyTypes);
    Check(0, (uint)vm.InvokeStatic("CoreProbe", "Start", typeof(uint), Type.EmptyTypes), 0x4B250B1B);
    uint[] expected = [0x95FC9112, 0x341C7D62, 0xB60BBE2D, 0xF279DA4D, 0x4142734A];
    for (int i = 0; i < expected.Length; i++)
        Check(i + 1, (uint)vm.InvokeStatic("CoreProbe", "Tick", typeof(uint), [typeof(byte), typeof(byte)],
            inputs[2 * i], inputs[2 * i + 1]), expected[i]);
    vm.InvokeStatic("CoreProbe", "Finish", typeof(void), Type.EmptyTypes);
    Console.WriteLine("PASS portable race opening");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.GetBaseException().Message);
    Console.Error.WriteLine(IlSession.GetGuestStackTrace(error) ?? error.ToString());
    return 1;
}
