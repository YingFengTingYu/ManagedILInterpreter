using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedILInterpreter;

if (Environment.GetEnvironmentVariable("SHOP_EXPECT_PORTABLE_ASSET") is { Length: > 0 } expectedAsset)
{
    var assembly = typeof(IlPackage).Assembly;
    const string expectedTarget = ".NETStandard,Version=v2.0";
    using var sha256 = SHA256.Create();
    byte[] actualHash = sha256.ComputeHash(File.ReadAllBytes(assembly.Location));
    byte[] expectedHash = sha256.ComputeHash(File.ReadAllBytes(expectedAsset));
    if (assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName != expectedTarget ||
        !actualHash.SequenceEqual(expectedHash))
        throw new InvalidOperationException("ShopHost did not load the expected packaged netstandard2.0 interpreter.");
    Console.Error.WriteLine($"Verified {expectedTarget}; SHA-256 {BitConverter.ToString(actualHash).Replace("-", string.Empty)}.");
}
if (args.Length < 3) throw new ArgumentException("Pass a package directory, entry DLL and operation (run, save, restock, stock, catalog, members or isolation).");
var options = new IlSessionOptions { PackageFileSystem = true, SystemInformation = true };
var limits = new IlLimits(100_000_000, TimeSpan.FromMinutes(3));
var package = ReadPackage(args[0]);
#if NETFRAMEWORK
Console.WriteLine($"{RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}");
#else
Console.WriteLine($"{RuntimeInformation.ProcessArchitecture}, dynamic code {RuntimeFeature.IsDynamicCodeSupported}");
#endif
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
                    Console.Error.WriteLine(error.Message);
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
        "run" => Run(guest, input),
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
    return 1;
}

IlPackage ReadPackage(string folder)
{
#if NETFRAMEWORK
    string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => path.Substring(root.Length).Replace('\\', '/'), File.ReadAllBytes);
#else
    var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(folder, path).Replace('\\', '/'), File.ReadAllBytes);
#endif
    return new IlPackage(args[1], files);
}
IlSession Open(IlPackage files) => IlSession.Load(options, files, limits);
static object? Run(IlSession session, string input) =>
    session.InvokeStatic("Shop.Rules", "Run", typeof(string), [typeof(string)], input);
static void Equal(string expected, object? actual)
{
    if (!Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}
