namespace ManagedILInterpreter;

/// <summary>Optional framework services available to guest code in this session.</summary>
public sealed class IlSessionOptions
{
    /// <summary>Mount the package resources at /package and create a private in-memory /tmp.</summary>
    public bool PackageFileSystem { get; init; }

    /// <summary>Allow guest queries about the host platform and processor.</summary>
    public bool SystemInformation { get; init; }
#if MANAGEDIL_FRAME_TIMER_PROBE
    /// <summary>Monotonic milliseconds used only by the opt-in desktop frame-timer experiment.</summary>
    public Func<long>? FrameClockMilliseconds { get; init; }
#endif
}
