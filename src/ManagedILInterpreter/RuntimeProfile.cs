namespace ManagedILInterpreter;

internal sealed partial record RuntimeProfile
{
    internal IReadOnlyList<IlPackage> Libraries { get; init; } = [];
    internal bool LayoutPseudoAttributes { get; init; }
#if MANAGEDIL_FRAME_TIMER_PROBE
    internal Func<long>? FrameClockMilliseconds { get; init; }
#endif
}
