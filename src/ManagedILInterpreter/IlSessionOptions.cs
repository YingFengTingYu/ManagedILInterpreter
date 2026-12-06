namespace ManagedILInterpreter;

/// <summary>Optional framework services available to guest code in this session.</summary>
public sealed class IlSessionOptions
{
    /// <summary>Mount the package resources at /package and create a private in-memory /tmp.</summary>
    public bool PackageFileSystem { get; init; }

    /// <summary>Allow guest queries about the host platform and processor.</summary>
    public bool SystemInformation { get; init; }
}
