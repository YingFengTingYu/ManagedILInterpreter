namespace ManagedILInterpreter;

public sealed partial class IlSession
{
    /// <summary>Runs a probe on a fresh package, then installs its live state if the probe succeeds.</summary>
    public object? Replace(IlPackage package, string typeName, string methodName, Type returnType, Type[] parameterTypes,
        object?[] arguments, Func<object?, bool>? accept = null, IlPackage[]? libraries = null)
    {
        ManagedVm previous;
        lock (gate)
        {
            previous = Runtime;
            libraries ??= this.libraries;
        }

        using var candidate = Load(options, package, limits, libraries);
        var result = candidate.InvokeStatic(typeName, methodName, returnType, parameterTypes, arguments);
        if (accept != null && !accept(result))
            throw new InvalidOperationException("The candidate package failed the host acceptance check.");

        lock (gate)
        {
            if (Runtime != previous)
                throw new InvalidOperationException("Another package replaced the session during validation.");
            instances.Clear();
            prepared.Clear();
            runtime = candidate.runtime;
            entry = candidate.entry;
            this.libraries = candidate.libraries;
            candidate.runtime = null;
        }
        previous.Dispose();
        return result;
    }
}
