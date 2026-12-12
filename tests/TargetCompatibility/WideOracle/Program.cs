using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedILInterpreter;

if (Marshal.SizeOf<PortableInt128>() != 16 || Marshal.SizeOf<PortableUInt128>() != 16)
    throw new InvalidOperationException("128-bit storage must occupy 16 bytes.");
var random = new Random(31909);
int signatures = 0, checks = 0;
Check(typeof(PortableInt128), typeof(Int128));
Check(typeof(PortableUInt128), typeof(UInt128));
Console.WriteLine($"PASS {signatures} 128-bit method signatures, {checks} value/exception comparisons");

int converter = 0;
var data = new byte[35];
for (int i = 0; i < 12_000; i++)
{
    random.NextBytes(data);
    int offset = i % 20;
    var signed = PortableBitConverter.ToInt128(data, offset);
    var unsigned = PortableBitConverter.ToUInt128(data, offset);
    var half = PortableBitConverter.ToHalf(data, offset);
    Compare(Observe(BitConverter.ToInt128(data, offset)), Observe(signed));
    Compare(Observe(BitConverter.ToUInt128(data, offset)), Observe(unsigned));
    Compare(BitConverter.HalfToUInt16Bits(BitConverter.ToHalf(data, offset)), half.Bits);
    Compare(Convert.ToHexString(BitConverter.GetBytes((Int128)ToNative(signed)!)), Convert.ToHexString(PortableBitConverter.GetBytes(signed)));
    Compare(Convert.ToHexString(BitConverter.GetBytes((UInt128)ToNative(unsigned)!)), Convert.ToHexString(PortableBitConverter.GetBytes(unsigned)));
    Compare(Convert.ToHexString(BitConverter.GetBytes(BitConverter.UInt16BitsToHalf(half.Bits))), Convert.ToHexString(PortableBitConverter.GetBytes(half)));
    Compare(unchecked((short)half.Bits), PortableBitConverter.HalfToInt16Bits(half));
    Compare(half.Bits, PortableBitConverter.HalfToUInt16Bits(half));
    Compare(half.Bits, PortableBitConverter.Int16BitsToHalf(unchecked((short)half.Bits)).Bits);
    Compare(half.Bits, PortableBitConverter.UInt16BitsToHalf(half.Bits).Bits);
}
foreach (byte[]? buffer in new byte[]?[] { null, [], new byte[1], new byte[15], new byte[16], new byte[17] })
foreach (int offset in new[] { int.MinValue, -1, 0, 1, 15, 16, int.MaxValue })
{
    Compare(Outcome(() => BitConverter.ToInt128(buffer!, offset)), Outcome(() => PortableBitConverter.ToInt128(buffer!, offset)));
    Compare(Outcome(() => BitConverter.ToUInt128(buffer!, offset)), Outcome(() => PortableBitConverter.ToUInt128(buffer!, offset)));
    Compare(Outcome(() => BitConverter.HalfToUInt16Bits(BitConverter.ToHalf(buffer!, offset))), Outcome(() => PortableBitConverter.ToHalf(buffer!, offset).Bits));
}
Console.WriteLine($"PASS {converter} native byte-layout and validation comparisons");

void Compare(object? expected, object? actual)
{
    if (!Equals(expected, actual))
        throw new InvalidOperationException($"Converter mismatch: {expected} != {actual}");
    converter++;
}

static object? Outcome(Func<object> operation)
{
    try { return Observe(operation()); }
    catch (ArgumentException e) { return (e.GetType(), e.ParamName); }
}

int encoding = 0;
byte[] sample = new byte[32];
for (int i = 0; i < 25_000; i++)
{
    random.NextBytes(sample);
    if (i % 3 == 0) sample.AsSpan(i % 10, 12).Fill(i % 2 == 0 ? (byte)255 : (byte)0);
    foreach (bool big in new[] { false, true })
    foreach (bool inputUnsigned in new[] { false, true })
    {
        var input = sample.AsSpan(0, i % 33);
        bool expectedSigned = NativeRead<Int128>(input, big, inputUnsigned, out var si);
        bool expectedUnsigned = NativeRead<UInt128>(input, big, inputUnsigned, out var ui);
        bool actualSigned = PortableWideEncoding.TryRead(input, big, inputUnsigned, true, out ulong sHigh, out ulong sLow);
        bool actualUnsigned = PortableWideEncoding.TryRead(input, big, inputUnsigned, false, out ulong uHigh, out ulong uLow);
        if (expectedSigned != actualSigned || expectedUnsigned != actualUnsigned ||
            !Equals(Observe(si), (sHigh, sLow)) || !Equals(Observe(ui), (uHigh, uLow)))
            throw new Exception($"Wide read mismatch on {Convert.ToHexString(input)}, big={big}, unsigned={inputUnsigned}");
        encoding += 2;
    }

    (ulong high, ulong low) = RandomWord();
    var signedNumber = new Int128(high, low);
    var unsignedNumber = new UInt128(high, low);
    if (NativeBitLength(signedNumber) != PortableWideEncoding.ShortestBitLength(high, low, signed: true) ||
        NativeBitLength(unsignedNumber) != PortableWideEncoding.ShortestBitLength(high, low, signed: false))
        throw new Exception("Shortest bit length differs.");
    encoding += 2;
    Span<byte> reference = sample.AsSpan(0, i % 17);
    Span<byte> actual = sample.AsSpan(16, i % 17);
    reference.Fill(0x52);
    actual.Fill(0x52);
    bool bigEndian = (i & 1) != 0;
    bool expectedWrite = NativeWrite(signedNumber, reference, bigEndian, out int expectedCount);
    bool actualWrite = PortableWideEncoding.TryWrite(actual, high, low, bigEndian, out int actualCount);
    if (expectedWrite != actualWrite || actualCount != expectedCount || !actual.SequenceEqual(reference))
        throw new Exception($"Wide write mismatch at size {actual.Length}");
    encoding++;
}
Console.WriteLine($"PASS {encoding} signed/unsigned endian and shortest-bit-length comparisons");

static bool NativeRead<T>(ReadOnlySpan<byte> bytes, bool big, bool isUnsigned, out T value) where T : System.Numerics.IBinaryInteger<T> =>
    big ? T.TryReadBigEndian(bytes, isUnsigned, out value) : T.TryReadLittleEndian(bytes, isUnsigned, out value);
static bool NativeWrite<T>(T value, Span<byte> bytes, bool big, out int written) where T : System.Numerics.IBinaryInteger<T> =>
    big ? value.TryWriteBigEndian(bytes, out written) : value.TryWriteLittleEndian(bytes, out written);
static int NativeBitLength<T>(T value) where T : System.Numerics.IBinaryInteger<T> => value.GetShortestBitLength();

void Check(Type helper, Type native)
{
    foreach (var implementation in helper.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static))
    {
        if (implementation.Name is "op_Implicit" or "op_Explicit" or "op_CheckedExplicit")
            continue; // The separate cast oracle distinguishes conversions by return type too.
        bool instance = !implementation.IsStatic;
        var parameterTypes = implementation.GetParameters().Select(p => p.ParameterType).ToArray();
        var expectedTypes = parameterTypes.Select(p => p == helper ? native : p.IsByRef && p.GetElementType() == helper
            ? native.MakeByRefType() : p).ToArray();
        var method = native.GetMethod(implementation.Name, expectedTypes)
            ?? throw new Exception($"No matching native method for {implementation}");
        signatures++;
        int arity = parameterTypes.Length + (instance ? 1 : 0);
        int[] shifts = [int.MinValue, -257, -129, -128, -127, -65, -64, -63, -1, 0, 1, 31, 32, 63, 64, 65, 95, 127, 128, 129, 257, int.MaxValue];
        (ulong, ulong)[] edges =
        [
            (0, 0), (0, 1), (0, 2), (0, 255), (0, 0x7fff_ffff), (0, 1UL << 63), (0, ulong.MaxValue),
            (1, 0), (1, 1), (1UL << 63, 0), (1UL << 63, 1), (long.MaxValue, 0), (long.MaxValue, ulong.MaxValue),
            (ulong.MaxValue, 0), (ulong.MaxValue, ulong.MaxValue), (ulong.MaxValue, ulong.MaxValue - 1)
        ];
        for (int i = 0; i < edges.Length; i++)
        for (int j = 0; j < (arity > 1 ? Math.Max(edges.Length, shifts.Length) : 1); j++)
        for (int k = 0; k < (arity > 2 ? edges.Length : 1); k++)
            Test([i, j, k], useEdges: true);
        for (int i = 0; i < 4500; i++)
            Test([0, 0, 0], useEdges: false);

        void Test(int[] indices, bool useEdges)
        {
            object? target = instance ? Make(helper, 0) : null;
            object? nativeTarget = target is not null ? ToNative(target) : null;
            var args = parameterTypes.Select((p, i) => Make(p, i + (instance ? 1 : 0))).ToArray();
            object?[] input = args.Select(ToNative).ToArray();

            var actual = Call(implementation, target, args);
            var expected = Call(method, nativeTarget, input);
            if (implementation.Name == "GetHashCode")
            {
                // HashCode.Combine intentionally has a process/library seed.
                if (!Equals(actual, Call(implementation, target, args)))
                    throw new Exception("Hash must be stable during one process");
            }
            else if (!Equals(expected, actual) || !args.Select(Observe).SequenceEqual(input.Select(Observe)))
            {
                throw new Exception($"{native.Name}.{method.Name}({string.Join(", ", input.Select(Observe))}): expected {expected}; got {actual}");
            }
            checks++;

            object? Make(Type type, int index)
            {
                if (type.IsByRef) return null;
                if (type == typeof(int)) return useEdges ? shifts[indices[index] % shifts.Length] : random.Next(int.MinValue, int.MaxValue);
                (ulong high, ulong low) = useEdges ? edges[indices[index] % edges.Length] : RandomWord();
                if (type == typeof(PortableInt128)) return new PortableInt128(high, low);
                if (type == typeof(PortableUInt128)) return new PortableUInt128(high, low);
                if (type == typeof(object)) return native == typeof(Int128) ? new PortableInt128(high, low) : new PortableUInt128(high, low);
                throw new NotSupportedException(type.Name);
            }
        }
    }
}

(ulong, ulong) RandomWord()
{
    Span<byte> bytes = stackalloc byte[16];
    random.NextBytes(bytes);
    return (BitConverter.ToUInt64(bytes), BitConverter.ToUInt64(bytes[8..]));
}

static object? ToNative(object? x) => x switch
{
    PortableInt128 p => new Int128(p.High, p.Low),
    PortableUInt128 p => new UInt128(p.High, p.Low),
    _ => x
};

static object? Observe(object? x) => x switch
{
    PortableInt128 p => (p.High, p.Low),
    PortableUInt128 p => (p.High, p.Low),
    Int128 i => ((ulong)((UInt128)i >> 64), (ulong)i),
    UInt128 u => ((ulong)(u >> 64), (ulong)u),
    ITuple t when t.Length == 2 => (Observe(t[0]), Observe(t[1])),
    _ => x
};

static object? Call(MethodInfo method, object? target, object?[] args)
{
    try { return Observe(method.Invoke(target, args)); }
    catch (TargetInvocationException e) when (e.InnerException is not null)
    {
        return (e.InnerException.GetType(), (e.InnerException as ArgumentException)?.ParamName);
    }
}
