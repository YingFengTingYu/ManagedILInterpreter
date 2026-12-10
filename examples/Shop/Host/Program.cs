using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedILInterpreter;

#if DEBUG
if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
{
    // The Windows apphost reserves 1.5 MiB for its initial thread. Debug interpreter
    // frames need more space to reach the sample's explicit guest call depth.
    int exitCode = 1;
    var worker = new Thread(() => exitCode = RunHost(), 8 * 1024 * 1024);
    worker.Start();
    worker.Join();
    return exitCode;
}
#endif

return RunHost();

int RunHost()
{
    if (args.Length < 3) throw new ArgumentException("Pass a package directory, entry DLL and operation (run, save, restock, stock, catalog, members, memberSnapshot or isolation).");
    var options = new IlSessionOptions { PackageFileSystem = true, SystemInformation = true,
                FillRandomBytes = bytes => System.Security.Cryptography.RandomNumberGenerator.Fill(bytes.Span) };
    // The full DLR probes walk the CLR member sets on Int32 and its numeric interfaces.
    // Give these compatibility checks their own bounded execution budget.
    var limits = args[2] is "members" or "memberSnapshot"
        ? new IlLimits(1_100_000_000, TimeSpan.FromMinutes(45), 512)
        : new IlLimits(100_000_000, TimeSpan.FromMinutes(3), 512);
    var package = ReadPackage(args[0]);
    Console.WriteLine($"{RuntimeInformation.ProcessArchitecture}, dynamic code {RuntimeFeature.IsDynamicCodeSupported}");
    try
    {
        if (args[2] == "members")
        {
            bool success = true;
            for (int run = 0; run < 2; run++)
            {
                using var session = Open(package);
                for (int i = 0; i < (run == 0 ? 2 : 1); i++)
                {
                    var timer = Stopwatch.StartNew();
                    string phase = run != 0 ? "fresh" : i == 0 ? "first" : "repeat";
                    try
                    {
                        var names = session.InvokeStatic("Shop.MemberProbe", "Int32Members", typeof(string), []);
                        Equal("int32 members found", names);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}\n{IlSession.GetGuestStackTrace(error)}");
                        success = false;
                    }
                    Console.WriteLine($"{phase} {session.LastInstructionCount} ticks {timer.Elapsed.TotalSeconds:F3}s");
                }
            }
            return success ? 0 : 1;
        }
        string input = File.ReadAllText(args[3]);
        if (args[2] == "isolation")
        {
            using var original = Open(package);
            using var other = Open(ReadPackage(args[4]));
            Equal(args[6], Run(original, input));
            Equal(args[7], Run(other, input));
            original.Replace(ReadPackage(args[5]), "Shop.Rules", "Run", typeof(string), [typeof(string)], [input],
                value => Equals(value, args[8]));
            Equal(args[7], Run(other, input));
            Console.WriteLine("Verified original, neighbor, replacement and neighbor again.");
            return 0;
        }
        using var guest = Open(package);
        var result = args[2] switch
        {
            "run" or "memberSnapshot" => Run(guest, input),
            "save" => guest.InvokeStatic("Shop.Saves", "Inspect", typeof(string), [typeof(string)], input),
            "restock" => guest.InvokeStatic("Shop.Saves", "RestockApple", typeof(string), [typeof(string)], input),
            "stock" => guest.InvokeStatic("Shop.Saves", "InspectStock", typeof(string), [typeof(string)], input),
            "catalog" => guest.InvokeStatic("Shop.Saves", "InspectCatalog", typeof(string), [typeof(string)], input),
            _ => throw new ArgumentException("Unknown operation.")
        };
        Console.WriteLine(result);
        if (args.Length > 4) Equal(args[4], result);
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{error.GetType().Name}: {error.Message}\n{IlSession.GetGuestStackTrace(error)}");
        for (var cause = error.InnerException; cause != null; cause = cause.InnerException)
            Console.Error.WriteLine($"{cause.GetType().Name}: {cause.Message}\n{IlSession.GetGuestStackTrace(cause)}");
        return 1;
    }

    IlPackage ReadPackage(string folder)
    {
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(folder, path).Replace('\\', '/'), File.ReadAllBytes);
        return new IlPackage(args[1], files);
    }
    IlSession Open(IlPackage files) => IlSession.Load(options, files, limits);
    static object? Run(IlSession session, string input) =>
        session.InvokeStatic("Shop.Rules", "Run", typeof(string), [typeof(string)], input);
    static void Equal(string expected, object? actual)
    {
        if (!Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
