using Bootsharp;
using ManagedILInterpreter;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static partial class ShopBrowser
{
    public static void Main() { }

    [Export]
    public static string Run(byte[] archive, string entry, string catalog)
    {
        try { return Receipt(archive, entry, catalog); }
        catch (Exception error)
        {
            var cause = error.GetBaseException();
            return cause.GetType().Name + " " + cause.Message + "\n" + IlSession.GetGuestStackTrace(cause);
        }
    }

    private static string Receipt(byte[] archive, string entry, string catalog)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Wasm || RuntimeFeature.IsDynamicCodeSupported)
            throw new InvalidOperationException("Expected a native WebAssembly host.");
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
        using var session = IlSession.Load(new IlSessionOptions { PackageFileSystem = true, SystemInformation = true },
            new IlPackage(entry, files), new IlLimits(100_000_000, TimeSpan.FromMinutes(3)));
        return (string)session.InvokeStatic("Shop.Rules", "Run", typeof(string), [typeof(string)], catalog)!;
    }
}
