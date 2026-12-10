using System.IO.Compression;
using System.Security.Cryptography;
using Mono.Cecil;

namespace ManagedILInterpreter;

// Only immutable image bytes are shared. Cecil definitions and guest statics belong to a session.
internal sealed class FrameworkPack
{
    internal static FrameworkPack Default { get; } = new();
    internal sealed record Image(string Name, string Identity, string Sha256, string? PreviousIdentity)
    {
        internal HashSet<string> DependencyReferences { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal bool Accepts(AssemblyNameReference reference) => Accepts(reference.FullName);
        internal bool Accepts(string identity) =>
            string.Equals(identity, Identity, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(identity, PreviousIdentity, StringComparison.OrdinalIgnoreCase) || DependencyReferences.Contains(identity);
    }

    private readonly Dictionary<string, Image> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Lazy<byte[]>> contents = new(StringComparer.OrdinalIgnoreCase);

    internal CoreClrBindings Bind(ManagedVm vm) => new CoreClr11Bindings(vm);

    private FrameworkPack()
    {
        using var manifest = new StreamReader(Resource("Manifest"));
        while (manifest.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            var columns = line.Split('\t');
            var image = new Image(columns[0], columns[1], columns[2], columns[3]);
            images.Add(image.Name, image);
            contents.Add(image.Name, new(() => ReadImage(image)));
        }
        using var references = new StreamReader(Resource("DependencyReferences"));
        while (references.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            var reference = AssemblyNameReference.Parse(line);
            if (!images.TryGetValue(reference.Name, out var image) ||
                !reference.PublicKeyToken.AsSpan().SequenceEqual(AssemblyNameReference.Parse(image.Identity).PublicKeyToken) ||
                !image.DependencyReferences.Add(line))
                throw new InvalidDataException($"Invalid BCL compatibility reference '{line}'.");
        }
    }

    internal Image? Find(string name) => images.GetValueOrDefault(name);
    internal ReadOnlyMemory<byte> Bytes(Image image) => contents[image.Name].Value;

    private static Stream Resource(string name) =>
        typeof(FrameworkPack).Assembly.GetManifestResourceStream("ManagedILInterpreter.Bcl." + name)
        ?? throw new InvalidDataException($"Missing BCL resource {name}.");

    private static byte[] ReadImage(Image image)
    {
        using var stream = Resource("Images");
        using var package = new ZipArchive(stream);
        var entry = package.GetEntry(image.Name + ".dll") ?? throw new InvalidDataException($"Missing BCL image {image.Identity}.");
        using var data = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        data.ReadExactly(bytes);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(image.Sha256)))
            throw new InvalidDataException($"BCL SHA-256 mismatch for {image.Identity}.");
        return bytes;
    }
}
