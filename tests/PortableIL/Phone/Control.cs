using System;
using System.IO;
using System.IO.Compression;
using System.Resources;
using System.Security.Cryptography;
using Mono.Cecil;

internal static class Program
{
    public static void Main(string[] args)
    {
        using (var archive = new ZipArchive(File.OpenRead(args[0]), ZipArchiveMode.Read))
        {
            Check(typeof(ModuleDefinition).Assembly.Location, Read(archive.GetEntry("Mono.Cecil.dll").Open()));
            Check(typeof(ManagedILInterpreter.Int32Session).Assembly.Location,
                Read(archive.GetEntry("ManagedILInterpreter.WP7.dll").Open()));
            var app = ModuleDefinition.ReadModule(new MemoryStream(Read(archive.GetEntry("Wp7Smoke.dll").Open())));
            foreach (var reference in app.AssemblyReferences)
                if (reference.Name == "PortableGuest") throw new Exception("Guest loaded as application code.");
            var resource = (EmbeddedResource)app.Resources[0];
            if (resource.Name != "Wp7Smoke.g.resources") throw new Exception("Missing app resources.");
            using (var resources = new ResourceReader(resource.GetResourceStream()))
            {
                var items = resources.GetEnumerator();
                while (items.MoveNext())
                {
                    if ((string)items.Key != "guest.bin") continue;
                    var image = Read((Stream)items.Value);
                    Check(args[1], image);
                    Console.WriteLine(Checks.Run(image));
                    return;
                }
            }
            throw new Exception("Guest missing from XAP.");
        }
    }

    private static byte[] Read(Stream stream)
    {
        using (stream)
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    private static void Check(string path, byte[] expected)
    {
        if (string.IsNullOrEmpty(path))
            throw new InvalidDataException("Loaded assembly has no path.");
        using (var stream = File.OpenRead(path))
        using (var sha = SHA256.Create())
        {
            if (BitConverter.ToString(sha.ComputeHash(stream)) != BitConverter.ToString(sha.ComputeHash(expected)))
                throw new InvalidDataException("Loaded the wrong assembly: " + path);
        }
    }
}
