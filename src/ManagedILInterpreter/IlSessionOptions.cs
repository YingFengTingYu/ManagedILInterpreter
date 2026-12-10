namespace ManagedILInterpreter;

/// <summary>Optional framework services available to guest code in this session.</summary>
public sealed class IlSessionOptions
{
    /// <summary>Observe method execution, runtime bindings and unsupported operations in this session.</summary>
    public Action<IlExecutionTrace>? Trace { get; init; }

    /// <summary>Supplies the processor count when SystemInformation is granted. Defaults to the host processor count.</summary>
    public Func<int>? ProcessorCountProvider { get; init; }

    /// <summary>Grants a session access to an entropy provider. The buffer is a copy owned by the bridge.</summary>
    public Action<Memory<byte>>? FillRandomBytes { get; init; }

    /// <summary>Grant read and enumeration access to package resources in a session-local virtual filesystem.</summary>
    public bool PackageFileSystem { get; init; }

    /// <summary>Allow guest queries about the host platform and processor.</summary>
    public bool SystemInformation { get; init; }
}
