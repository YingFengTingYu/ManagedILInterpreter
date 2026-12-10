namespace ManagedILInterpreter;

internal sealed partial record RuntimeProfile
{
    internal IReadOnlyList<IlPackage> Libraries { get; init; } = [];
    internal Action<Memory<byte>>? FillRandomBytes { get; init; }
    internal Func<int>? ProcessorCountProvider { get; init; }
    internal FrameworkPack? Framework { get; init; }
    internal Action<IlExecutionTrace>? Trace { get; init; }
    internal bool LayoutPseudoAttributes { get; init; }
}
