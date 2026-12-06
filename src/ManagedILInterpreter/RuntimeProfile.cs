namespace ManagedILInterpreter;

internal sealed partial record RuntimeProfile
{
    internal IReadOnlyList<IlPackage> Libraries { get; init; } = [];
    internal bool LayoutPseudoAttributes { get; init; }
}
