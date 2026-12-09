using System;
using System.IO;
using System.Security.Cryptography;

internal static class Program
{
    public static void Main(string[] args)
    {
        if (args.Length != 3)
            throw new ArgumentException("Supply the guest DLL, Cecil SHA-256 and probe SHA-256.");

        // Check the actual loaded binaries, not merely files next to the launcher.
        Check(typeof(Mono.Cecil.ModuleDefinition).Assembly.Location, args[1]);
        Check(typeof(Wp7CecilProbe.Reader).Assembly.Location, args[2]);
        Console.WriteLine(Wp7CecilProbe.Reader.Inspect(File.ReadAllBytes(args[0])));
    }

    private static void Check(string path, string expected)
    {
        if (string.IsNullOrEmpty(path))
            throw new InvalidDataException("Loaded assembly has no path.");
        using (var stream = File.OpenRead(path))
        using (var sha = SHA256.Create())
        {
            string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Loaded the wrong assembly: " + path);
        }
    }
}
