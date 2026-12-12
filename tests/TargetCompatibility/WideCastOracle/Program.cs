using System.Reflection;
using ManagedILInterpreter;

var pairs = new Dictionary<Type, Type>
{
    [typeof(PortableHalf)] = typeof(Half),
    [typeof(PortableInt128)] = typeof(Int128),
    [typeof(PortableUInt128)] = typeof(UInt128)
};
var random = new Random(11_667);
int signatures = 0, comparisons = 0;
foreach (var (portable, actual) in pairs)
{
    foreach (var operation in actual.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Where(m => m.Name is "op_Implicit" or "op_Explicit" or "op_CheckedExplicit"))
    {
        var referenceType = operation.GetParameters().Single().ParameterType;
        Type Map(Type t) => pairs.FirstOrDefault(p => p.Value == t).Key ?? t;
        var implementation = portable.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Single(m => m.Name == operation.Name && m.ReturnType == Map(operation.ReturnType) &&
                m.GetParameters().Single().ParameterType == Map(referenceType));
        signatures++;
        foreach (var arg in Inputs(referenceType))
        {
            var expected = Call(operation, arg);
            var candidate = Call(implementation, ToPortable(arg));
            if (!Equals(expected, candidate))
                throw new Exception($"{actual.Name}.{operation.Name} {referenceType.Name} -> {operation.ReturnType.Name}, input {arg}: {expected} != {candidate}");
            comparisons++;
        }
    }
}
Console.WriteLine($"PASS {signatures} wide/half conversion signatures and {comparisons} value/exception comparisons");

IEnumerable<object> Inputs(Type type)
{
    if (type == typeof(Half))
    {
        for (int i = 0; i <= ushort.MaxValue; i++)
            yield return BitConverter.UInt16BitsToHalf((ushort)i);
        yield break;
    }
    double[] values = [
        double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, 0.0, 0.75, -0.75, 1.5, -1.5, 65503, 65519, 65520,
        Math.ScaleB(1, 127), Math.BitIncrement(Math.ScaleB(1, 127)), Math.BitDecrement(Math.ScaleB(1, 127)),
        Math.ScaleB(1, 128), Math.BitIncrement(Math.ScaleB(1, 128)), Math.BitDecrement(Math.ScaleB(1, 128)),
        -Math.ScaleB(1, 127), Math.BitIncrement(-Math.ScaleB(1, 127)), Math.BitDecrement(-Math.ScaleB(1, 127)),
        double.MaxValue, double.MinValue, double.Epsilon, -double.Epsilon
    ];
    if (type == typeof(double))
        foreach (var value in values) yield return value;
    if (type == typeof(float))
        foreach (var value in values) yield return (float)value;
    if (type == typeof(decimal))
        foreach (decimal value in new[] { decimal.MinValue, decimal.MaxValue, -1m, -0.99999999999m, -0.1m, 0m, 0.1m, 1m })
            yield return value;

    ulong[] bits = [0, 1, 2, 3, 127, 128, 255, 256, 0xffff, 0x10000, int.MaxValue, 1UL << 31, uint.MaxValue,
        1UL << 32, (1UL << 53) - 1, 1UL << 53, (1UL << 53) + 1, (1UL << 53) + 3, long.MaxValue, 1UL << 63,
        (1UL << 63) + 1, ulong.MaxValue - 1, ulong.MaxValue];
    foreach (ulong high in bits)
    foreach (ulong low in bits)
        yield return ConvertInput(type, high, low);

    byte[] bytes = new byte[16];
    for (int i = 0; i < 12_000; i++)
    {
        random.NextBytes(bytes);
        yield return ConvertInput(type, BitConverter.ToUInt64(bytes, 8), BitConverter.ToUInt64(bytes));
    }
}

static object ConvertInput(Type t, ulong high, ulong low)
{
    if (t == typeof(Int128)) return new Int128(high, low);
    if (t == typeof(UInt128)) return new UInt128(high, low);
    if (t == typeof(double)) return BitConverter.UInt64BitsToDouble(low);
    if (t == typeof(float)) return BitConverter.UInt32BitsToSingle((uint)low);
    if (t == typeof(decimal)) return (decimal)(long)low / 100_000m;
    if (t == typeof(long)) return (long)low;
    if (t == typeof(ulong)) return low;
    if (t == typeof(nint)) return (nint)low;
    if (t == typeof(nuint)) return (nuint)low;
    if (t == typeof(int)) return (int)low;
    if (t == typeof(uint)) return (uint)low;
    if (t == typeof(short)) return (short)low;
    if (t == typeof(ushort)) return (ushort)low;
    if (t == typeof(sbyte)) return (sbyte)low;
    if (t == typeof(byte)) return (byte)low;
    if (t == typeof(char)) return (char)low;
    throw new NotSupportedException(t.Name);
}

static object ToPortable(object value) => value switch
{
    Half h => PortableHalf.FromBits(BitConverter.HalfToUInt16Bits(h)),
    Int128 i => new PortableInt128((ulong)((UInt128)i >> 64), (ulong)i),
    UInt128 u => new PortableUInt128((ulong)(u >> 64), (ulong)u),
    _ => value
};

static object? Call(MethodInfo method, object input)
{
    try
    {
        return method.Invoke(null, [input]) switch
        {
            Half h => BitConverter.HalfToUInt16Bits(h),
            PortableHalf p => p.Bits,
            Int128 i => ((ulong)((UInt128)i >> 64), (ulong)i),
            UInt128 u => ((ulong)(u >> 64), (ulong)u),
            PortableInt128 p => (p.High, p.Low),
            PortableUInt128 p => (p.High, p.Low),
            float f => BitConverter.SingleToUInt32Bits(f),
            double d => BitConverter.DoubleToUInt64Bits(d),
            var result => result
        };
    }
    catch (TargetInvocationException e) when (e.InnerException is not null)
    {
        return (e.InnerException.GetType(), (e.InnerException as ArgumentException)?.ParamName);
    }
}
