using System.Numerics;
using System.Reflection;
using ManagedILInterpreter;

Assembly portable = typeof(PortableBitOperations).Assembly;
int checks = 0, exactSignatures = 0;
var random = new Random(0x9876);
byte[] bytes = new byte[8];

Check(typeof(BitOperations), "ManagedILInterpreter.PortableBitOperations");
foreach (Type type in new[] { typeof(sbyte), typeof(byte), typeof(short), typeof(ushort),
    typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(char), typeof(float), typeof(double), typeof(decimal) })
    Check(type, $"ManagedILInterpreter.PortableScalar.{type.Name}Bits");
Console.WriteLine($"PASS {exactSignatures} exact bit/classification signatures, {checks} value/exception comparisons");

int multiply = 0;
foreach (var pair in new (long, long)[] { (0, 0), (-1, -1), (long.MinValue, -1), (long.MinValue, long.MinValue),
    (long.MaxValue, -1), (long.MinValue, long.MaxValue), (long.MaxValue, long.MaxValue) })
    Multiply(pair.Item1, pair.Item2);
for (int i = 0; i < 50_000; i++)
{
    random.NextBytes(bytes); long a = BitConverter.ToInt64(bytes);
    random.NextBytes(bytes); long b = BitConverter.ToInt64(bytes);
    Multiply(a, b);
}
Console.WriteLine($"PASS {multiply} signed and unsigned native product comparisons");

int guards = 0;
Guard<sbyte>(sbyte.MinValue, -1, 0, sbyte.MaxValue);
Guard<byte>(0, 1, byte.MaxValue);
Guard<short>(short.MinValue, -1, 0, short.MaxValue);
Guard<ushort>(0, 1, ushort.MaxValue);
Guard<int>(int.MinValue, -1, 0, int.MaxValue);
Guard<uint>(0u, 1u, uint.MaxValue);
Guard<long>(long.MinValue, -1, 0, long.MaxValue);
Guard<ulong>(0, 1, ulong.MaxValue);
Guard<nint>(nint.MinValue, -1, 0, nint.MaxValue);
Guard<nuint>(0, 1, nuint.MaxValue);
Guard<float>(0, -0f, -1, 1, float.PositiveInfinity, float.NegativeInfinity,
    BitConverter.Int32BitsToSingle(unchecked((int)0xffc12233)), BitConverter.Int32BitsToSingle(0x7fc12233));
Guard<double>(0, -0d, -1, 1, double.PositiveInfinity, double.NegativeInfinity,
    BitConverter.UInt64BitsToDouble(0xfff8000000001111), BitConverter.UInt64BitsToDouble(0x7ff8000000001111));
Guard<decimal>(0m, new decimal(0, 0, 0, true, 7), decimal.MaxValue, decimal.MinValue);
Console.WriteLine($"PASS {guards} generic argument-guard comparisons");

void Guard<T>(params T[] values) where T : struct, INumberBase<T>
{
    foreach (T value in values)
    foreach (bool includeZero in new[] { false, true })
    {
        var expected = ArgumentError(() =>
        {
            if (includeZero)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, "argument");
            else
                ArgumentOutOfRangeException.ThrowIfNegative(value, "argument");
        });
        var actual = ArgumentError(() => PortableArgumentGuard.Check(value, "argument", includeZero));
        if (!Equals(expected, actual))
            throw new Exception($"Guard mismatch: for {typeof(T)} {value}, {expected} != {actual}");
        guards++;
    }
}

static (string?, object?, string)? ArgumentError(Action test)
{
    try { test(); return null; }
    catch (ArgumentOutOfRangeException e) { return (e.ParamName, e.ActualValue, e.Message); }
}

void Multiply(long a, long b)
{
    nint n1 = (nint)a, n2 = (nint)b;
    nint nHi = nint.BigMul(n1, n2, out nint nLo);
    if (PortableNativeMultiply.SignedNative(n1, n2, out nint nActual) != nHi || nActual != nLo)
        throw new Exception($"Signed native multiplication differs: {n1} * {n2}");
    nuint u1 = (nuint)a, u2 = (nuint)b;
    nuint nuHi = nuint.BigMul(u1, u2, out nuint nuLo);
    if (PortableNativeMultiply.UnsignedNative(u1, u2, out nuint nuActual) != nuHi || nuActual != nuLo)
        throw new Exception($"Unsigned native multiplication differs: {u1} * {u2}");
    multiply += 2;
}

void Check(Type nativeType, string portableName)
{
    Type portableType = portable.GetType(portableName, throwOnError: true)!;
    foreach (var implementation in portableType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
    {
        var signature = implementation.GetParameters().Select(p => p.ParameterType).ToArray();
        var native = nativeType.GetMethod(implementation.Name, BindingFlags.Static | BindingFlags.Public, signature)
            ?? throw new Exception($"Native member absent: {nativeType}.{implementation}");
        if (native.ReturnType != implementation.ReturnType)
            throw new Exception($"Return type mismatch: {native}");
        exactSignatures++;
        ulong[] edges = [0, 1, 2, 0x7F, 0x80, 0xFF, 0xFFFF, 0x8000, int.MaxValue, 1UL << 31,
            uint.MaxValue, long.MaxValue, 1UL << 63, ulong.MaxValue, 0x7FC00001, 0x7FF8000000000001];
        int[] shifts = [int.MinValue, -129, -65, -33, -17, -9, -1, 0, 1, 7, 8, 15, 16, 31, 32, 63, 64, 65, int.MaxValue];
        foreach (ulong bits in edges)
        foreach (int n in signature.Length == 2 && signature[1] == typeof(int) ? shifts : [0])
            Compare(native, implementation, signature, bits, n);
        if (nativeType == typeof(char))
            for (ulong b = 0; b <= char.MaxValue; b++)
                Compare(native, implementation, signature, b, 0);
        for (int i = 0; i < 512; i++)
        {
            random.NextBytes(bytes);
            Compare(native, implementation, signature, BitConverter.ToUInt64(bytes), random.Next(int.MinValue, int.MaxValue));
        }
    }
}

void Compare(MethodInfo native, MethodInfo implementation, Type[] signature, ulong bits, int shift)
{
    object?[] args = signature.Length == 1 ? [Number(signature[0], bits)] :
        [Number(signature[0], bits), Number(signature[1], unchecked((ulong)(long)shift))];
    var expected = Observe(native, args);
    var actual = Observe(implementation, args);
    if (!Equals(actual, expected))
        throw new Exception($"{native.DeclaringType}.{native.Name}({string.Join(",", args)}): expected {expected}; got {actual}");
    checks++;
}

static object? Observe(MethodInfo method, object?[] args)
{
    try
    {
        object? value = method.Invoke(null, args);
        return value switch
        {
            float f => BitConverter.SingleToUInt32Bits(f),
            double d => BitConverter.DoubleToUInt64Bits(d),
            decimal d => string.Join(",", decimal.GetBits(d)),
            _ => value
        };
    }
    catch (TargetInvocationException e) when (e.InnerException is not null)
    {
        return (e.InnerException.GetType(), (e.InnerException as ArgumentException)?.ParamName);
    }
}

static object Number(Type type, ulong bits)
{
    unchecked
    {
        if (type == typeof(sbyte)) return (sbyte)bits;
        if (type == typeof(byte)) return (byte)bits;
        if (type == typeof(short)) return (short)bits;
        if (type == typeof(ushort)) return (ushort)bits;
        if (type == typeof(int)) return (int)bits;
        if (type == typeof(uint)) return (uint)bits;
        if (type == typeof(long)) return (long)bits;
        if (type == typeof(ulong)) return bits;
        if (type == typeof(nint)) return (nint)bits;
        if (type == typeof(nuint)) return (nuint)bits;
        if (type == typeof(char)) return (char)bits;
        if (type == typeof(float)) return BitConverter.UInt32BitsToSingle((uint)bits);
        if (type == typeof(double)) return BitConverter.UInt64BitsToDouble(bits);
        if (type == typeof(decimal)) return (long)bits / 100m;
        throw new ArgumentException(type.FullName);
    }
}
