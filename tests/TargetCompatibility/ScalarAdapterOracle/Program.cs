using ManagedILInterpreter;
using System.Reflection;

const string AdapterNamespace = "ManagedILInterpreter.PortableScalar.";
var random = new Random(733);
int assertions = 0;
foreach (var referenceType in new[] { typeof(TimeSpan), typeof(Guid), typeof(Math), typeof(MathF) })
{
    var shim = typeof(PortableHalf).Assembly.GetType(AdapterNamespace + referenceType.Name + "Bits", throwOnError: true)!;
    int signatures = 0, before = assertions;
    foreach (var implementation in shim.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Static))
    {
        bool constructor = implementation.Name == "Construct";
        bool instance = implementation.Name.EndsWith("_Instance", StringComparison.Ordinal);
        string name = instance ? implementation.Name[..^9] : implementation.Name;
        Type[] full = implementation.GetParameters().Select(p => p.ParameterType).ToArray();
        Type[] parameters = instance ? full[1..] : full;
        MethodBase reference = constructor ? referenceType.GetConstructor(parameters)! : referenceType
            .GetMethods(BindingFlags.Public | (instance ? BindingFlags.Instance : BindingFlags.Static))
            .Single(m => m.Name == name && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters) &&
                m.ReturnType == NativeType(implementation.ReturnType));
        if (reference == null)
            throw new Exception($"No matching framework member for {implementation}");
        signatures++;

        for (int i = 0; i < 24; i++)
        for (int j = 0; j < (full.Length >= 2 ? 24 : 1); j++)
        for (int k = 0; k < (full.Length >= 3 ? 24 : 1); k++)
        {
            var edges = new[] { i, j, k };
            Check(reference, implementation, instance, full.Select((type, index) => Value(type, edges[index % 3])).ToArray());
        }
        for (int i = 0; i < 4500; i++)
            Check(reference, implementation, instance, full.Select(type => Value(type, -1)).ToArray());

        if (name == "FromMinutes" && parameters.Length == 4)
            Check(reference, implementation, instance, [100_000_000_000_000_000L, -6_000_000_000_000_000_000L, 0L, 7L]);
    }
    Console.WriteLine($"PASS {referenceType.Name}: {signatures} signatures, {assertions - before} comparisons");
}

static Type NativeType(Type type) => type == typeof(PortableInt128) ? typeof(Int128) :
    type == typeof(PortableUInt128) ? typeof(UInt128) : type;

void Check(MethodBase reference, MethodInfo implementation, bool instance, object?[] args)
{
    var candidateArgs = (object?[])args.Clone();
    var expectedArgs = instance ? args[1..] : args;
    var expected = Invoke(reference, instance ? args[0] : null, expectedArgs);
    var actual = Invoke(implementation, null, candidateArgs);
    var comparedArgs = instance ? candidateArgs[1..] : candidateArgs;
    bool unspecifiedNaN = implementation.Name == "FusedMultiplyAdd" &&
        (expected is float f && actual is float g && float.IsNaN(f) && float.IsNaN(g) ||
         expected is double d && actual is double e && double.IsNaN(d) && double.IsNaN(e));
    if ((!unspecifiedNaN && !Equals(Observe(expected), Observe(actual))) || !comparedArgs.Select(Observe).SequenceEqual(expectedArgs.Select(Observe)))
        throw new InvalidOperationException($"{reference.DeclaringType}.{reference.Name}({string.Join(", ", args.Select(Observe))}): " +
            $"expected {Observe(expected)}, actual {Observe(actual)}");
    assertions++;
}

static object? Observe(object? value) => value switch
{
    float f => $"0x{BitConverter.SingleToUInt32Bits(f):x8}",
    double d => $"0x{BitConverter.DoubleToUInt64Bits(d):x16}",
    byte[] b => Convert.ToHexString(b),
    Int128 i => ((ulong)((UInt128)i >> 64), (ulong)i),
    UInt128 u => ((ulong)(u >> 64), (ulong)u),
    PortableInt128 p => (p.High, p.Low),
    PortableUInt128 p => (p.High, p.Low),
    _ => value
};

static object? Invoke(MethodBase method, object? receiver, object?[] args)
{
    try { return method is ConstructorInfo constructor ? constructor.Invoke(args) : method.Invoke(receiver, args); }
    catch (TargetInvocationException e) when (e.InnerException is not null)
    {
        return (e.InnerException.GetType(), (e.InnerException as ArgumentException)?.ParamName);
    }
}

object? Value(Type type, int edge)
{
    if (type.IsByRef) return null;
    long[] whole = [0, -1, 1, -2, 2, 10, -16, 5555, long.MinValue, long.MaxValue, long.MinValue + 1,
        long.MaxValue - 1, 922_337_203_685_477_580L, -922_337_203_685_477_580L, 9, -9, 5, -5, 999, -999,
        int.MinValue, int.MaxValue, 50, -50];
    int[] exponent = [int.MinValue, -4097, -1075, -1074, -1023, -1022, -150, -149, -127, -126, -2, -1, 0, 1,
        2, 126, 127, 128, 1022, 1023, 1024, 4097, int.MaxValue, 9];
    double[] fp = [0, -0.0, 1, -1, 0.5, -0.5, 0.05, -0.05, double.Epsilon, double.MaxValue,
        double.PositiveInfinity, double.NegativeInfinity, double.NaN, 0.3, -0.3, 0.9, -0.9,
        double.BitIncrement(0.5), double.BitDecrement(0.5), 0.000_05, -0.000_05, 5000.1, -5000.1, 2];

    Span<byte> bytes = stackalloc byte[16];
    random.NextBytes(bytes);
    long value = edge >= 0 ? whole[edge] : random.Next(2) == 0 ? BitConverter.ToInt64(bytes) : random.Next(-1000, 1000);
    if (type == typeof(MidpointRounding)) return (MidpointRounding)(edge >= 0 ? edge - 2 : random.Next(-2, 7));
    if (type == typeof(Guid)) return new Guid(bytes);
    if (type == typeof(TimeSpan)) return new TimeSpan(value);
    if (type == typeof(bool)) return (value & 1) != 0;
    if (type == typeof(long)) return value;
    if (type == typeof(ulong)) return (ulong)value;
    if (type == typeof(int)) return edge >= 0 ? exponent[edge] : (int)value;
    if (type == typeof(uint)) return (uint)value;
    if (type == typeof(nint)) return (nint)value;
    if (type == typeof(nuint)) return (nuint)value;
    if (type == typeof(short)) return (short)value;
    if (type == typeof(ushort)) return (ushort)value;
    if (type == typeof(sbyte)) return (sbyte)value;
    if (type == typeof(byte)) return (byte)value;
    if (type == typeof(decimal)) return value / 1000m;
    if (type == typeof(float)) return edge >= 0 ? (float)fp[edge] : BitConverter.Int32BitsToSingle((int)value);
    if (type == typeof(double)) return edge >= 0 ? fp[edge] : random.Next(2) == 0
        ? random.NextDouble() * 2 - 1 : BitConverter.Int64BitsToDouble(value);
    throw new NotSupportedException(type.Name);
}
