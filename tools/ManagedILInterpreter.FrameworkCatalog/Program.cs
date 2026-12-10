using System.IO.Compression;
using Mono.Cecil;

if (args is ["pack-images", var archive, var directory, var digest, var manifest, var destination])
{
    PackImages.Write(archive, directory, digest, manifest, destination);
    return;
}

var runtime = args[0];
var output = Path.GetFullPath(args[1]);
using var catalog = new FrameworkCatalog(runtime);
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
string temporary = output + "." + Path.GetRandomFileName() + ".tmp";
try
{
    using (var stream = File.Create(temporary))
    using (var compressed = new DeflateStream(stream, CompressionLevel.Optimal))
    using (var writer = new BinaryWriter(compressed))
    {
        catalog.Write(writer);
    }
    File.Move(temporary, output, overwrite: true);
}
finally
{
    File.Delete(temporary);
}
