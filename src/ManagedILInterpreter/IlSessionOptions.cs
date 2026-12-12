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
#if MANAGEDIL_FRAME_TIMER_PROBE
    /// <summary>Monotonic milliseconds used only by the opt-in desktop frame-timer experiment.</summary>
    public Func<long>? FrameClockMilliseconds { get; init; }
#endif
}
