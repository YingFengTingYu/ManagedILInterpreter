using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Numerics;
using System.Text.Json;
using Microsoft.VisualBasic;
using Microsoft.VisualBasic.CompilerServices;

namespace TargetCompatibility;

public static class Probes
{
    public static int Arithmetic(int x) => x * 3 + 2;
    public static int Clamp(int x) => Math.Clamp(x, 0, 10);
    public static int WideNumber(int x)
    {
        Int128 wide = (Int128)long.MaxValue + x;
        return (int)(wide - long.MaxValue);
    }

    private readonly struct Unit(Int128 value)
    {
        internal Int128 Raw { get; } = value;
    }

    private static Int128 Sum(Unit first, Int128 second, int last) => first.Raw + second + last;

    private static async Task<int> AwaitSum(int seed, Task<int> input, bool withStruct)
    {
        Int128 n = ((Int128)seed << 68) ^ 19;
        // Leave each kind of operand on the stack across a runtime await.
        Int128 result = withStruct ? Sum(new Unit(n), n + seed, await input)
                                   : n + (n + seed + await input);
        return unchecked((int)(result ^ (result >> 64)));
    }

    public static async Task<int> WideAwait(int seed)
    {
        var gate = new TaskCompletionSource<int>();
        var word = AwaitSum(seed, gate.Task, true);
        var number = AwaitSum(seed, gate.Task, false);
        if (word.IsCompleted || number.IsCompleted) return -1;
        gate.SetResult(seed);
        int result = await word;
        if (result != await number) return -2;
        int sync = await AwaitSum(seed, gate.Task, true);
        return result == sync ? result : -3;
    }

    private static T Add<T>(T left, T right) where T : INumber<T> => unchecked(left + right);
    private static T AddChecked<T>(T left, T right) where T : INumber<T> => checked(left + right);

    public static int GenericWideCarry(int x)
    {
        var result = Add((Int128)ulong.MaxValue, (Int128)x);
        return (int)(result >> 64);
    }

    public static bool GenericWideWrap(int _)
        => Add(Int128.MaxValue, Int128.One) == Int128.MinValue;

    public static bool GenericWideChecked(int direction)
    {
        Int128 edge = direction > 0 ? Int128.MaxValue : Int128.MinValue;
        try { return AddChecked(edge, direction) == Int128.Zero; }
        catch (OverflowException) { return true; }
    }

    public static int GenericWideCheckedNoOverflow(int x)
        => (int)AddChecked<Int128>(-3, x);

    private static T FoldInteger<T>(T x, int n) where T : IBinaryInteger<T>
    {
        var (q, r) = T.DivRem(x, T.One + T.One);
        return T.RotateLeft(q, n) ^ r;
    }

    private static bool ClassifyInteger<T>(T x, bool negative) where T : IBinaryInteger<T>, IMinMaxValue<T> =>
        T.IsFinite(x) && T.IsInteger(x) && T.IsCanonical(x) &&
        T.IsNegative(x) == negative && T.IsPositive(x) != negative &&
        T.IsOddInteger(x) && !T.IsSubnormal(x) && x >= T.MinValue && x <= T.MaxValue;

    public static bool WideInterfaceBitMath(int x)
    {
        Int128 signed = -9;
        UInt128 unsigned = 9;
        return FoldInteger(signed, x) == 12 && FoldInteger(unsigned, x) == 17 &&
            ClassifyInteger(signed, true) && ClassifyInteger(unsigned, false);
    }

    public static bool WideGeneratedByteMethods(int x)
    {
        UInt128 u = new(0x00ff_0011_2233_4455, (ulong)x);
        var bytes = BitConverter.GetBytes(u);
        Int128 high = Int128.BigMul(Int128.MinValue, x, out Int128 low);
        return BitConverter.ToUInt128(bytes, 0) == u && high == -2 &&
            low == Int128.MinValue;
    }

    private static bool WideBytes<T>(T value, bool isUnsigned, int shortest) where T : IBinaryInteger<T>
    {
        var buffer = new byte[18];
        if (value.GetByteCount() != 16 || value.GetShortestBitLength() != shortest ||
            value.WriteBigEndian(buffer, 1) != 16)
            return false;
        if (!T.TryReadBigEndian(new ReadOnlySpan<byte>(buffer, 1, 16), isUnsigned, out var big) || big != value)
            return false;
        if (!value.TryWriteLittleEndian(new Span<byte>(buffer, 1, 16), out int written) || written != 16 ||
            T.ReadLittleEndian(new ReadOnlySpan<byte>(buffer, 1, 16), isUnsigned) != value)
            return false;
        return !value.TryWriteBigEndian(new Span<byte>(buffer, 0, 15), out written) && written == 0;
    }

    public static bool WideInterfaceBytes(int x) =>
        WideBytes<Int128>(-x, false, 2) && WideBytes<UInt128>((UInt128)(uint)x, true, 2);

    public static bool PortableNativeAndGuard(int x)
    {
        var productHigh = nint.BigMul(nint.MaxValue, x, out nint low);
        var productUHigh = nuint.BigMul(nuint.MaxValue, (nuint)(uint)x, out nuint lowUnsigned);
        bool correct = productHigh == 1 && nint.PopCount(low) == IntPtr.Size * 8 - 2 &&
            productUHigh == 2 && nuint.LeadingZeroCount(lowUnsigned) == 0;
        double negativeZero = -0.0;
        try { ArgumentOutOfRangeException.ThrowIfNegative(negativeZero, "sample"); }
        catch (ArgumentOutOfRangeException e) { return correct && e.ParamName == "sample"; }
        return false;
    }

    public static int PortablePrimitiveBits(int shift)
    {
        int a = byte.RotateLeft(0x81, shift);
        int b = short.PopCount(-1);
        int c = BitOperations.TrailingZeroCount(0x80000000UL);
        return a + b + c + (char.IsAsciiHexDigitUpper('F') && float.IsFinite(0) ? 1000 : 0);
    }

    public static int HalfNumber(int x) => (int)((Half)x + (Half)2);
    public static int RuneValue(int x) => new Rune(x).Value;
    public static string RuneText(int x) => Rune.TryCreate(x, out var scalar) ? scalar.ToString() : "invalid";

    public static int BitCount(int x) => System.Numerics.BitOperations.PopCount((uint)x);
    public static long FloatToIntegerSlots(int x)
    {
        double d = x == 0 ? double.PositiveInfinity : x == 1 ? -0.9 : 4294967295.0;
        return (long)(sbyte)d + ((long)(uint)d << 16) + ((long)(nint)d >> 48);
    }
    public static int CheckedFloatToSigned(int x)
    {
        double d = x == 0 ? -128.9 : -129.1;
        try { return checked((sbyte)d); }
        catch (OverflowException) { return 101; }
    }
    public static long WidenUnsigned(int x) => (uint)x;
    public static long IntegerOpcodeMix(int x)
    {
        long signed = -1;
        long unsignedShifted = signed >>> x;
        uint quotient = unchecked((uint)signed) / (uint)x;
        nint native = x;
        return unsignedShifted - quotient + (long)(native << 3);
    }
    public static bool UnsignedOpcodeOverflow(int x)
    {
        try { return checked(uint.MaxValue + (uint)x) == 0; }
        catch (OverflowException) { return true; }
    }

    public static bool StorageHalf(int x)
    {
        var a = new Half[2];
        var bytes = new byte[2];
        bytes[0] = (byte)x;
        bytes[1] = 0xfe;
        if (!BinaryPrimitives.TryReadHalfLittleEndian(bytes, out a[1]))
            return false;
        object box = a[0];
        Unsafe.Unbox<Half>(box) = a[1];
        var h = (Half)box;
        BinaryPrimitives.WriteHalfBigEndian(bytes, h);
        return bytes[0] == 0xfe && bytes[1] == x &&
            box.GetType().FullName == "System.Half" && Unsafe.SizeOf<Half>() == 2;
    }

    public static bool StorageInt128(int x)
    {
        var a = new Int128[2];
        var bytes = new byte[16];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(x + 3 * i);
        var value = BinaryPrimitives.ReadInt128BigEndian(bytes);
        object box = a[0];
        Unsafe.Unbox<Int128>(box) = value;
        a[1] = (Int128)box;
        BinaryPrimitives.WriteInt128LittleEndian(bytes, a[1]);
        for (int i = 0; i < bytes.Length; i++)
            if (bytes[i] != (byte)(x + 3 * (15 - i)))
                return false;
        return box.GetType().FullName == "System.Int128" && Unsafe.SizeOf<Int128>() == 16;
    }

    public static bool StorageUInt128(int x)
    {
        var a = new UInt128[2];
        Span<byte> bytes = MemoryMarshal.AsBytes(new Span<UInt128>(a));
        if (bytes.Length != 32)
            return false;
        bytes[0] = (byte)x;
        bytes[7] = 0x75;
        bytes[15] = 0xe6;
        a[1] = a[0];
        object box = a[1];
        if (box.GetType().FullName != "System.UInt128" || Unsafe.SizeOf<UInt128>() != 16)
            return false;
        var encoded = new byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(encoded, (UInt128)box);
        for (int i = 0; i < encoded.Length; i++)
            if (encoded[i] != bytes[i + 16])
                return false;
        return encoded[0] == x && encoded[7] == 0x75 && encoded[15] == 0xe6;
    }

    public static bool AdapterDuration(int x)
    {
        var t = new TimeSpan(0, 0, 0, 0, 0, x);
        var u = (TimeSpan.FromMicroseconds(x + 0.375) + t).Multiply(1.5);
        if (u.Ticks != 34 || u.Nanoseconds != 400 || u.Microseconds != 3 || (u / 2).Ticks != 17)
            return false;
        return TimeSpan.FromMinutes(100_000_000_000_000_000L, -6_000_000_000_000_000_000L, microseconds: 27).Ticks == 270;
    }

    public static bool AdapterGuid(int _)
    {
        var g = Guid.Parse("00112233-4455-6677-ab99-aabbccddeeff");
        return g.Variant == 10 && g.Version == 6 && g.ToByteArray(true)[1] == 17;
    }

    public static bool AdapterMath(int x)
    {
        double d = Math.FusedMultiplyAdd(1.000000007450580596923828125, 0.999999992549419403076171875, -1);
        float f = MathF.FusedMultiplyAdd(1.0001220703125f, 0.9998779296875f, -1);
        return d == -5.5511151231257827021181583404541015625e-17 && f == -1.490116119384765625e-8f &&
            BitConverter.DoubleToUInt64Bits(Math.ScaleB(x * 0.25, -1074)) == 1 &&
            BitConverter.DoubleToUInt64Bits(Math.BitIncrement(-0.0)) == 1 &&
            Math.BigMul(long.MinValue, -1L) == new Int128(0, 1UL << 63) &&
            MathF.Round(-1.625f, 2, MidpointRounding.ToEven) == -1.62f;
    }

    public static string FrameworkMetadata(int _) => typeof(Int128).FullName!;
    public static string ExceptionType(int x)
    {
        try { return (12 / x).ToString(); }
        catch (DivideByZeroException e) { return e.GetType().FullName!; }
    }

    public static string VbCapture(int line)
    {
        ProjectData.ClearProjectError();
        ProjectData.SetProjectError(new InvalidOperationException("capture"), line);
        var err = Information.Err();
        string snapshot = err.Erl.ToString() + ":" + err.GetException()!.Message;
        ProjectData.ClearProjectError();
        return snapshot + ":" + err.Number.ToString();
    }

    public static string VbCreate(int number)
    {
        var error = ProjectData.CreateProjectError(number);
        return error.GetType().FullName!;
    }

    public static bool PortableIntegerContracts(int x)
    {
        static T Add<T>(T a, T b) where T : IBinaryInteger<T> => a + b;
        static T Shift<T>(T a, int b) where T : IBinaryInteger<T> => a >>> b;
        static T MaximumMagnitude<T>(T a, T b) where T : IBinaryInteger<T> => T.MaxMagnitude(a, b);
        static T Create<T, U>(U a) where T : IBinaryInteger<T> where U : INumberBase<U> => T.CreateTruncating(a);
        static (T, T) Divide<T>(T a, T b) where T : IBinaryInteger<T> => T.DivRem(a, b);
        static bool Read<T>(ReadOnlySpan<byte> bytes, out T result) where T : IBinaryInteger<T> =>
            T.TryReadBigEndian(bytes, true, out result);

        var pair = Divide(-247, x);
        var bytes = new byte[] { 0, 127 };
        bool read = Read<sbyte>(bytes, out var value);
        bytes[1] = 128;
        bool overflow = Read<sbyte>(bytes, out var zero);
        return Add((byte)250, (byte)10) == 4 && Shift((sbyte)-128, 9) == 64 &&
            MaximumMagnitude(-200L, 10L) == -200L && pair.Item1 == -82 && pair.Item2 == -1 &&
            Create<short, decimal>(999999.5m) == short.MaxValue &&
            Create<byte, int>(-1) == 255 && Create<nint, double>(double.NaN) == 0 &&
            read && value == 127 && !overflow && zero == 0;
    }

    public static bool PortableIntegerParse(int x)
    {
        static T Parse<T>(ReadOnlySpan<char> text, System.Globalization.NumberStyles style) where T : IBinaryInteger<T> =>
            T.Parse(text, style, null);
        static bool TryParseUtf8<T>(ReadOnlySpan<byte> text, out T result) where T : IBinaryInteger<T> =>
            T.TryParse(text, null, out result);
        byte[] bytes = [52, 50];
        var parsed = Parse<sbyte>("11111111".AsSpan(), System.Globalization.NumberStyles.BinaryNumber);
        return parsed == -1 && Parse<short>("F00D".AsSpan(), System.Globalization.NumberStyles.HexNumber) == -4083 &&
            TryParseUtf8(bytes, out int number) && number == 39 + x;
    }

    public static bool VbOwnedState(int line)
    {
        ProjectData.ClearProjectError();
        var err = Information.Err();
        try { err.Raise(11, "Guest", "label", "page", 43); }
        catch (DivideByZeroException e)
        {
            ProjectData.SetProjectError(e, line);
            bool same = ReferenceEquals(err.GetException(), e) && err.Description == "label" &&
                err.Source == "Guest" && err.HelpFile == "page" && err.HelpContext == 43 && err.Erl == line && err.Number == 11;
            ProjectData.ClearProjectError();
            return same && err.Number == 0 && err.Description == "" && Conversion.ErrorToString(1) == null;
        }
        return false;
    }

    public static bool PortableBigIntegerContracts(int x)
    {
        static T Rotate<T>(T value, int bits) where T : IBinaryInteger<T> => T.RotateLeft(value, bits);
        static T Unsigned<T>(T value, int bits) where T : IBinaryInteger<T> => value >>> bits;
        static T Read<T>(ReadOnlySpan<byte> bytes) where T : IBinaryInteger<T> => T.ReadBigEndian(bytes, true);
        static bool Write<T>(T value, Span<byte> bytes, out int written) where T : IBinaryInteger<T> =>
            value.TryWriteBigEndian(bytes, out written);
        static int Bytes<T>(T value) where T : IBinaryInteger<T> => value.GetByteCount();
        static T Binary<T>(string value) where T : IBinaryInteger<T> =>
            T.Parse(value, System.Globalization.NumberStyles.BinaryNumber, null);
        static T Create<T>(double value) where T : INumberBase<T> => T.CreateSaturating(value);

        BigInteger number = new BigInteger(-1);
        BigInteger result = Unsigned(number, x);
        byte[] bytes = [0, 0, 0, 0, 99];
        bool written = Write(result, bytes.AsSpan(), out var count);
        return result == 536870911 && Rotate(new BigInteger(1), 33) == 2 && Bytes(result) == 4 &&
            number.GetBitLength() == 0 && BigInteger.PopCount(number) == 32 && BigInteger.Log2(result) == 28 &&
            written && count == 4 && bytes[0] == 31 && bytes[4] == 99 &&
            Read<BigInteger>(bytes.AsSpan(0, count)) == result &&
            BigInteger.Parse("10000001", System.Globalization.NumberStyles.BinaryNumber) == -127 &&
            Binary<BigInteger>("01111111") == 127 && Create<BigInteger>(double.NaN) == BigInteger.Zero;
    }

    public static bool PortableScalarOverloadsProbe(int microseconds)
    {
        var fields = ",  first  ,, , second, third".Split(',', 2,
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var fields2 = " -- x --- ".Split("--", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var source = "éAb,C";
        byte[] encoded = Encoding.UTF8.GetBytes(source, 0, 2);
        var when = new DateTime(2026, 12, 9, 3, 0, 0, 123, microseconds, DateTimeKind.Utc);
        var offset = new DateTimeOffset(2026, 12, 9, 11, 0, 0, 123, microseconds, TimeSpan.FromHours(8));
        var word = new UInt128(0x1020304050607080UL, 0x90A0B0C0D0E0F000UL);
        var reversed = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(word);
        return fields.Length == 2 && fields[0] == "first" && fields[1] == "second, third" &&
            fields2.Length == 2 && fields2[0] == "x" && fields2[1] == "-" &&
            source.StartsWith('é') && source.EndsWith('C') && source.Contains('a', StringComparison.OrdinalIgnoreCase) &&
            source.Contains("b,", StringComparison.OrdinalIgnoreCase) &&
            source.IndexOf('c', StringComparison.OrdinalIgnoreCase) == 4 &&
            "xxxabcxxx".Trim('x') == "abc" && "  a".TrimStart() == "a" && "a  ".TrimEnd() == "a" &&
            encoded.Length == 3 && encoded[0] == 195 && encoded[1] == 169 && encoded[2] == 65 &&
            Encoding.UTF8.GetByteCount(source, 0, 2) == 3 &&
            when.Ticks % 10000 == microseconds * 10 && when.Kind == DateTimeKind.Utc && offset.UtcTicks == when.Ticks &&
            reversed == new UInt128(0x00F0E0D0C0B0A090UL, 0x8070605040302010UL);
    }

    public static bool PortableDecimalContracts(int value)
    {
        static T Round<T>(T x, int digits, MidpointRounding mode) where T : IFloatingPoint<T> => T.Round(x, digits, mode);
        static bool IsCanonical<T>(T x) where T : INumberBase<T> => T.IsCanonical(x);
        static T Create<T>(double x) where T : INumberBase<T> => T.CreateSaturating(x);
        static T Parse<T>(ReadOnlySpan<byte> text) where T : INumberBase<T> =>
            T.Parse(text, System.Globalization.NumberStyles.Number, null);
        static U Convert<T, U>(T input) where T : IFloatingPoint<T> where U : IBinaryInteger<U> =>
            T.ConvertToInteger<U>(input);

        decimal x = -4.000100m;
        byte[] text = [52, 50, 46, 51, 53];
        return Round(x, 2, MidpointRounding.ToNegativeInfinity) == -4.01m &&
            decimal.Round(x, 2, MidpointRounding.ToPositiveInfinity) == -4m &&
            !IsCanonical(230.00m) && IsCanonical(230m) &&
            Create<decimal>(double.NaN) == decimal.Zero && Create<decimal>(double.PositiveInfinity) == decimal.MaxValue &&
            Convert<decimal, byte>(-4.1m) == 0 && Convert<decimal, byte>(1000m) == 255 &&
            Parse<decimal>(text) == 42m + value / 100m;
    }

    public static bool PortableWideParseCreate(int x)
    {
        static T Parse<T>(ReadOnlySpan<char> input, System.Globalization.NumberStyles style) where T : IBinaryInteger<T> =>
            T.Parse(input, style, null);
        static T Create<T, U>(U input) where T : IBinaryInteger<T> where U : INumberBase<U> => T.CreateTruncating(input);
        static bool TryParse<T>(ReadOnlySpan<byte> input, out T value) where T : IBinaryInteger<T> =>
            T.TryParse(input, null, out value);
        byte[] utf8 = [52, 50];
        var a = Parse<Int128>("80000000000000000000000000000000".AsSpan(), System.Globalization.NumberStyles.HexNumber);
        var b = UInt128.Parse("340282366920938463463374607431768211455");
        return a == Int128.MinValue && b == UInt128.MaxValue &&
            !Int128.TryParse("170141183460469231731687303715884105728", out var zero) && zero == 0 &&
            TryParse(utf8, out UInt128 output) && (int)output == 39 + x &&
            Create<UInt128, long>(-1) == UInt128.MaxValue && Create<Int128, decimal>(-5.99m) == -5;
    }

    public static bool PortableFloatingParse(int x)
    {
        static T Parse<T>(string text) where T : IParsable<T> => T.Parse(text, null);
        static bool ParseBytes<T>(ReadOnlySpan<byte> utf8, out T value) where T : IUtf8SpanParsable<T> =>
            T.TryParse(utf8, null, out value);
        var h = Half.Parse("1.0004882812500000000000001");
        float f = Parse<float>("1.00000005960464477539062500000000000001");
        byte[] tiny = [50, 46, 53, 101, 45, 51, 50, 52];
        return BitConverter.HalfToUInt16Bits(h) == 0x3c00 + x && BitConverter.SingleToUInt32Bits(f) == 0x3f800000 + x &&
            ParseBytes(tiny, out double d) && BitConverter.DoubleToInt64Bits(d) == x &&
            BitConverter.DoubleToInt64Bits(Parse<double>("-0.0")) == long.MinValue;
    }

    public static bool PortableNumberFormattingProbe(int _)
    {
        static bool Write<T>(T n, Span<byte> bytes, out int written, string format) where T : IUtf8SpanFormattable =>
            n.TryFormat(bytes, out written, format.AsSpan(), System.Globalization.CultureInfo.InvariantCulture);
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Half rounded = BitConverter.UInt16BitsToHalf(0x2400);
        Half negativeZero = BitConverter.UInt16BitsToHalf(0x8000);
        Int128 minus = -1;
        Int128 large = 123455;
        BigInteger big = new BigInteger(1234);
        byte[] data = [99, 99, 99, 99, 99, 99, 99, 99, 99];
        bool ok = Write(big, data.AsSpan(), out int wrote, "D");
        bool refused = Write(big, data.AsSpan(4, 2), out int clipped, "D");
        bool wideRefused = Write(large, data.AsSpan(6, 1), out int wideClipped, "D");
        IComparable comparable = (IComparable)minus;
        return rounded.ToString("R", culture) == "0.01563" && negativeZero.ToString("0.00", culture) == "-0.00" &&
            minus.ToString("X34", culture) == "00FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF" &&
            large.ToString("G3", culture) == "1.23E+05" && new BigInteger(-8).ToString("B6", culture) == "111000" &&
            ok && wrote == 4 && data[0] == 49 && data[3] == 52 && !refused && clipped == 0 &&
            data[4] == 49 && data[5] == 50 && !wideRefused && wideClipped == 0 && data[6] == 99 &&
            comparable.CompareTo(Int128.Zero) < 0 && comparable.CompareTo(null) == 1;
    }

    public static int BinaryStreamRoundTrip(int value)
    {
        using var stream = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(value);
        writer.Flush();
        stream.Position = 0;
        using var reader = new System.IO.BinaryReader(stream, Encoding.UTF8, true);
        return reader.ReadInt32();
    }

    public static int PriorityQueueOrder(int value)
    {
        var queue = new System.Collections.Generic.PriorityQueue<int, int>();
        queue.Enqueue(value, 7);
        queue.Enqueue(value + 1, 2);
        queue.Enqueue(value + 2, 4);
        return queue.Dequeue() * 100 + queue.Dequeue() * 10 + queue.Dequeue();
    }

    public static string JsonRoundTrip(int _)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var dto = JsonSerializer.Deserialize<ProbeDto>("{\"VALUE\":42}", options)!;
        return JsonSerializer.Serialize(dto, options);
    }

    public sealed class ProbeDto
    {
        public int Value { get; set; }
    }
}
