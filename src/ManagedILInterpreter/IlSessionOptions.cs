namespace ManagedILInterpreter;

/// <summary>Optional framework services available to guest code in this session.</summary>
public sealed class IlSessionOptions
{
    /// <summary>Check dependencies as they execute. A failure may follow guest side effects.
    /// Defaults to preflighting all statically reachable methods before entry.</summary>
    public bool ValidateOnDemand { get; init; }

    /// <summary>Mount the package resources at /package and create a private in-memory /tmp.</summary>
    public bool PackageFileSystem { get; init; }

    /// <summary>Allow guest queries about the host platform and processor.</summary>
    public bool SystemInformation { get; init; }
}
