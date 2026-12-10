using System.IO.Compression;
using System.Security.Cryptography;
using Mono.Cecil;

internal static class PackImages
{
    internal static void Write(string archive, string directory, string expectedHash, string manifest, string output)
    {
        using var source = File.OpenRead(archive);
        if (!Convert.ToHexString(SHA256.HashData(source)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"BCL package SHA-256 mismatch: {archive}");
        source.Position = 0;
        using var package = new ZipArchive(source);
        var expected = File.ReadLines(manifest).Where(line => !line.StartsWith('#'))
            .Select(line => line.Split('\t')).ToDictionary(row => row[0] + ".dll", StringComparer.OrdinalIgnoreCase);
        string temporary = output + "." + Path.GetRandomFileName();
        try
        {
            using (var packed = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var entry in package.Entries.Where(e => e.FullName == directory + "/" + e.Name &&
                    e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    using var raw = entry.Open();
                    using var bytes = new MemoryStream();
                    raw.CopyTo(bytes);
                    if (!expected.Remove(entry.Name, out var row) || row.Length != 4 ||
                        !SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))).AsSpan().SequenceEqual(Convert.FromHexString(row[2])))
                        throw new InvalidDataException($"BCL manifest mismatch for {entry.Name}.");
                    bytes.Position = 0;
                    using var assembly = AssemblyDefinition.ReadAssembly(bytes);
                    if (assembly.Name.FullName != row[1])
                        throw new InvalidDataException($"BCL manifest identity mismatch for {entry.Name}.");
                    var image = packed.CreateEntry(entry.Name, CompressionLevel.Fastest);
                    image.LastWriteTime = entry.LastWriteTime;
                    using var stream = image.Open();
                    bytes.WriteTo(stream);
                }
                if (expected.Count != 0) throw new InvalidDataException("Missing BCL images: " + string.Join(", ", expected.Keys));
            }
            File.Move(temporary, output, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
