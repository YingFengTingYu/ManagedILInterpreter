using System.Numerics;
using System.Runtime.CompilerServices;
using ManagedILInterpreter;

int count = 0;
var random = new Random(734550);
byte[] bytes = new byte[8];

Test<sbyte>(8, false, x => (byte)x);
Test<byte>(8, true, x => x);
Test<short>(16, false, x => (ushort)x);
Test<ushort>(16, true, x => x);
Test<int>(32, false, x => (uint)x);
Test<uint>(32, true, x => x);
Test<long>(64, false, x => (ulong)x);
Test<ulong>(64, true, x => x);
Test<nint>(IntPtr.Size * 8, false, x => IntPtr.Size == 8 ? (ulong)x : (uint)x);
Test<nuint>(IntPtr.Size * 8, true, x => x);
Console.WriteLine($"PASS {count} primitive numeric conversion comparisons");

void Test<T>(int width, bool unsigned, Func<T, ulong> bits) where T : IBinaryInteger<T>
{
    double maximum = Math.ScaleB(1, width - (unsigned ? 0 : 1));
    double minimum = unsigned ? 0 : -maximum;
    foreach (double edge in new[] { double.MinValue, double.MaxValue, double.NegativeInfinity, double.PositiveInfinity, double.NaN,
        -double.Epsilon, -0.0, 0.0, double.Epsilon, -1.1, -0.9, 0.9, 1.1, -257, -65537, 123456.875,
        maximum, Math.BitDecrement(maximum), Math.BitIncrement(maximum), maximum - 1, maximum - 0.25, maximum + 1,
        minimum, Math.BitDecrement(minimum), Math.BitIncrement(minimum), minimum - 0.25,
        int.MinValue, int.MaxValue, uint.MaxValue, (double)uint.MaxValue + 1, (double)int.MaxValue + 1,
        (double)long.MinValue, (double)long.MaxValue })
        Float(edge);
    foreach (long edge in new long[] { long.MinValue, long.MaxValue, -(long)uint.MaxValue, uint.MaxValue,
        int.MinValue, int.MaxValue, int.MaxValue + 1L, -129, -128, -1, 0, 1, 127, 128, 255, 256 })
        Integer(edge);

    for (int i = 0; i < 12_000; i++)
    {
        random.NextBytes(bytes);
        long raw = BitConverter.ToInt64(bytes);
        Float(i % 3 == 0 ? raw / 100_000.0 : BitConverter.Int64BitsToDouble(raw));
        Integer(raw);
    }

    void Float(double x)
    {
        Check(() => width < 32 ? Narrow(x, width, unsigned) : bits(T.CreateTruncating(x)),
            () => PortableIntegerConversion.FromFloat(x, width, unsigned, false), $"unchecked {x:R}");
        Check(() => bits(T.CreateChecked(x)), () => PortableIntegerConversion.FromFloat(x, width, unsigned, true), $"checked {x:R}");
    }

    void Integer(long x)
    {
        Check(() => bits(T.CreateTruncating(x)), () => PortableIntegerConversion.FromSigned(x, width, unsigned, false), $"unchecked {x}");
        Check(() => bits(T.CreateChecked(x)), () => PortableIntegerConversion.FromSigned(x, width, unsigned, true), $"checked {x}");
        ulong u = (ulong)x;
        Check(() => bits(T.CreateTruncating(u)), () => PortableIntegerConversion.FromUnsigned(u, width, unsigned, false), $"unchecked {u}");
        Check(() => bits(T.CreateChecked(u)), () => PortableIntegerConversion.FromUnsigned(u, width, unsigned, true), $"checked {u}");
    }

    void Check(Func<ulong> expected, Func<ulong> actual, string input)
    {
        if (Observe(expected) != Observe(actual))
            throw new InvalidOperationException($"{typeof(T)} conversion: {input}");
        count++;
    }
}
static ulong? Observe(Func<ulong> f)
{
    try { return f(); } catch (OverflowException) { return null; }
}
[MethodImpl(MethodImplOptions.NoInlining)]
static ulong Narrow(double d, int width, bool unsigned) => (width, unsigned) switch
{
    (8, true) => (byte)d, (8, false) => (byte)(sbyte)d,
    (16, true) => (ushort)d, (16, false) => (ushort)(short)d,
    _ => throw new InvalidOperationException()
};
