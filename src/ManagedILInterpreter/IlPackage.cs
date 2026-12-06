namespace ManagedILInterpreter;

/// <summary>A snapshot of package-relative files, including an entry assembly and its private dependencies.</summary>
public sealed class IlPackage
{
    private readonly Func<string, ReadOnlyMemory<byte>> read;
    public string EntryPoint { get; }
    internal IReadOnlyCollection<string> Paths { get; }
    internal ReadOnlyMemory<byte> ReadBytes(string path) => read(path);

    public IlPackage(string entryPoint, IReadOnlyDictionary<string, byte[]> files)
    {
        ValidatePath(entryPoint);
        ArgumentNullException.ThrowIfNull(files);
        var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in files)
        {
            ValidatePath(path);
            ArgumentNullException.ThrowIfNull(bytes);
            snapshot.Add(path, (byte[])bytes.Clone());
        }
        if (!snapshot.ContainsKey(entryPoint))
            throw new FileNotFoundException($"Missing entry file '{entryPoint}'.", entryPoint);

        EntryPoint = entryPoint;
        Paths = snapshot.Keys;
        read = path => snapshot.TryGetValue(path, out var contents) ? contents :
            throw new FileNotFoundException($"Missing package file '{path}'.", path);
    }

    // Adapters with an immutable package can share its storage for the lifetime of the session.
    internal IlPackage(string entryPoint, IReadOnlyCollection<string> paths, Func<string, ReadOnlyMemory<byte>> read)
    {
        EntryPoint = entryPoint;
        Paths = paths;
        this.read = read;
    }

    private static void ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) ||
            path.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException($"Expected a package-relative path, got '{path}'.", nameof(path));
    }
}
