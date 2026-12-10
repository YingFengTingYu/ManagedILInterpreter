using Bootsharp;
using ManagedILInterpreter;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static partial class ShopBrowser
{
    public static void Main() { }

    [Export]
    public static string Run(byte[] archive, string entry, string operation, string input)
    {
        try
        {
            using var session = Open(archive, entry);
            return Invoke(session, operation, input);
        }
        catch (Exception error) { return Describe(error); }
    }

    [Export]
    public static string Replace(byte[] originalArchive, byte[] neighborArchive, byte[] replacementArchive, string entry, string catalog)
    {
        try
        {
            using var original = Open(originalArchive, entry);
            using var neighbor = Open(neighborArchive, entry);
            string first = Invoke(original, "run", catalog);
            string before = Invoke(neighbor, "run", catalog);
            string third = (string)original.Replace(ReadPackage(replacementArchive, entry),
                "Shop.Rules", "Run", typeof(string), [typeof(string)], [catalog])!;
            string after = Invoke(neighbor, "run", catalog);
            return string.Join("\n", first, before, third, after);
        }
        catch (Exception error) { return Describe(error); }
    }

    private static string Invoke(IlSession session, string operation, string input)
    {
        var (type, method) = operation switch
        {
            "run" => ("Shop.Rules", "Run"),
            "save" => ("Shop.Saves", "Inspect"),
            "restock" => ("Shop.Saves", "RestockApple"),
            "stock" => ("Shop.Saves", "InspectStock"),
            "catalog" => ("Shop.Saves", "InspectCatalog"),
            _ => throw new ArgumentException($"Unknown operation '{operation}'.", nameof(operation))
        };
        return (string)session.InvokeStatic(type, method, typeof(string), [typeof(string)], input)!;
    }

    private static string Describe(Exception error)
    {
        var cause = error.GetBaseException();
        return cause.GetType().Name + " " + cause.Message + "\n" + IlSession.GetGuestStackTrace(cause);
    }

    private static IlSession Open(byte[] archive, string entry)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Wasm || RuntimeFeature.IsDynamicCodeSupported)
            throw new InvalidOperationException("Expected a native WebAssembly host.");
        return IlSession.Load(new IlSessionOptions { PackageFileSystem = true, SystemInformation = true,
            FillRandomBytes = bytes => System.Security.Cryptography.RandomNumberGenerator.Fill(bytes.Span) },
            ReadPackage(archive, entry), new IlLimits(100_000_000, TimeSpan.FromMinutes(10), 512));
    }

    private static IlPackage ReadPackage(byte[] archive, string entry)
    {
        using var zip = new ZipArchive(new MemoryStream(archive));
        var files = new Dictionary<string, byte[]>();
        foreach (var file in zip.Entries)
        {
            if (file.Name.Length == 0) continue;
            using var input = file.Open();
            using var output = new MemoryStream();
            input.CopyTo(output);
            files.Add(file.FullName.Replace('\\', '/'), output.ToArray());
        }
        return new IlPackage(entry, files);
    }
}
