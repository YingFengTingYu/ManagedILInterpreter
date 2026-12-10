namespace ManagedILInterpreter;

public enum IlExecutionKind { GuestIL, FrameworkIL, RuntimeBinding, Unimplemented, Denied, FrameworkCacheHit }

public sealed record IlExecutionTrace(IlExecutionKind Kind, string Assembly, string Member, string? Detail = null);
