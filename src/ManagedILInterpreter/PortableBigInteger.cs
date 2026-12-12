using System.Globalization;
using System.Numerics;
using System.Text;

namespace ManagedILInterpreter;

// The fixed-width generic representation is a sequence of 32-bit words.
// Ordinary ToByteArray uses the minimal two's-complement representation instead.
internal static class PortableBigInteger
{
    public static long GetBitLength(BigInteger value)
    {
        byte[] bytes = (value.Sign < 0 ? ~value : value).ToByteArray();
        int top = bytes.Length - 1;
        if (top > 0 && bytes[top] == 0) top--;
        return 8L * top + (32 - PortableBitOperations.LeadingZeroCount((uint)bytes[top]));
    }

    private static int WordWidth(BigInteger value, bool signed) =>
        checked((int)(32 * Math.Max(1, (GetBitLength(value) + (signed && value.Sign < 0 ? 1 : 0) + 31) / 32)));

    public static int GenericByteCount(BigInteger value) => WordWidth(value, signed: true) / 8;

    public static BigInteger LeadingZeroCount(BigInteger value) =>
        value.Sign < 0 ? BigInteger.Zero : new BigInteger(WordWidth(value, signed: false) - GetBitLength(value));

    public static BigInteger TrailingZeroCount(BigInteger value)
    {
        if (value.IsZero) return new BigInteger(32);
        byte[] bytes = value.ToByteArray();
        int index = 0;
        while (bytes[index] == 0) index++;
        return new BigInteger(8L * index + PortableBitOperations.TrailingZeroCount((uint)bytes[index]));
    }

    public static BigInteger PopCount(BigInteger value)
    {
        if (value.Sign >= 0)
            return new BigInteger(CountByteBits(value.ToByteArray()));
        long width = WordWidth(BigInteger.Abs(value), signed: false);
        return new BigInteger(width - CountByteBits((~value).ToByteArray()));
    }

    private static long CountByteBits(byte[] bytes)
    {
        long result = 0;
        foreach (byte b in bytes) result += PortableBitOperations.PopCount((uint)b);
        return result;
    }

    public static BigInteger Log2(BigInteger value)
    {
        if (value.Sign < 0)
            throw new ArgumentOutOfRangeException("value", "Non-negative number required.");
        return new BigInteger(Math.Max(0, GetBitLength(value) - 1));
    }

    public static BigInteger Rotate(BigInteger value, int count, bool right)
    {
        if (value.IsZero || count == 0) return value;
        int width = WordWidth(value, signed: true);
        int left = (int)((right ? -(long)count : count) % width);
        if (left < 0) left += width;
        if (left == 0) return value;

        BigInteger modulo = BigInteger.One << width;
        BigInteger mask = modulo - BigInteger.One;
        BigInteger word = value & mask;
        BigInteger rotated = ((word << left) | (word >> (width - left))) & mask;
        return value.Sign < 0 && rotated >= (modulo >> 1) ? rotated - modulo : rotated;
    }

    public static BigInteger UnsignedShift(BigInteger value, int count)
    {
        if (value.IsZero || count == 0) return value;
        if (count < 0) return count == int.MinValue ? (value << int.MaxValue) << 1 : value << -count;
        if (value.Sign >= 0) return value >> count;

        int width = WordWidth(value, signed: true);
        if (count >= width) return BigInteger.MinusOne;
        var modulo = BigInteger.One << width;
        var shifted = (value & (modulo - BigInteger.One)) >> count;
        // Whole-word shifts preserve the sign of the new high word if its top bit is set.
        if ((count & 31) == 0 && shifted >= (BigInteger.One << (width - count - 1)))
            shifted -= BigInteger.One << (width - count);
        return shifted;
    }

    public static BigInteger CopySign(BigInteger value, BigInteger sign) => sign.Sign < 0 ? -BigInteger.Abs(value) : BigInteger.Abs(value);
    public static BigInteger Magnitude(BigInteger a, BigInteger b, bool maximum)
    {
        int compare = BigInteger.Abs(a).CompareTo(BigInteger.Abs(b));
        return compare == 0 ? (maximum ? BigInteger.Max(a, b) : BigInteger.Min(a, b)) :
            compare > 0 == maximum ? a : b;
    }

    public static (BigInteger Quotient, BigInteger Remainder) DivRem(BigInteger left, BigInteger right)
    {
        var quotient = BigInteger.DivRem(left, right, out var remainder);
        return (quotient, remainder);
    }

    internal const NumberStyles AllowBinary = (NumberStyles)1024;
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool Parse(string? text, NumberStyles? styles, IFormatProvider provider, bool attempt, out BigInteger value)
    {
        NumberStyles style = styles ?? NumberStyles.Integer;
        if ((style & AllowBinary) == 0)
        {
            if (attempt) return BigInteger.TryParse(text, style, provider, out value);
            value = BigInteger.Parse(text!, style, provider);
            return true;
        }

        if (text is null && !attempt) throw new ArgumentNullException("value");
        if ((style & ~(NumberStyles.Any | NumberStyles.AllowHexSpecifier | AllowBinary)) != 0 ||
            (style & NumberStyles.AllowHexSpecifier) != 0)
            throw new ArgumentException("Invalid number style for binary input.", "style");

        int first = 0, last = text?.Length ?? 0;
        if ((style & NumberStyles.AllowLeadingWhite) != 0)
            while (first < last && IsParseWhitespace(text![first])) first++;
        if ((style & NumberStyles.AllowTrailingWhite) != 0)
            while (last > first && IsParseWhitespace(text![last - 1])) last--;
        int bits = last - first;
        if (bits == 0) return InvalidBinary(attempt, out value);

        // .NET parses in 32-bit blocks. Trailing NULs in a block terminate the
        // numeric parse, but still occupy positions in its sign-extension width.
        byte[] bytes = new byte[(bits + 7) / 8];
        int length = bits & 31;
        if (length == 0) length = 32;
        for (int i = first; i < last; i += length, length = 32)
        {
            uint word = 0;
            int limit = i + length, digit = i;
            for ( ; digit < limit && text![digit] is '0' or '1'; digit++)
                word = (word << 1) | (uint)(text![digit] - '0');
            if (digit == i) return InvalidBinary(attempt, out value);
            while (digit < limit && text![digit] == '\0') digit++;
            if (digit != limit) return InvalidBinary(attempt, out value);
            int offset = (last - limit) / 8;
            for (int b = 0; b < (length + 7) / 8; b++)
                bytes[offset + b] = (byte)(word >> (8 * b));
        }
        if ((bits & 7) != 0 && text![first] == '1')
            bytes[bytes.Length - 1] |= (byte)(255 << (bits & 7));
        value = new BigInteger(bytes);
        return true;
    }

    private static bool InvalidBinary(bool attempt, out BigInteger value)
    {
        if (!attempt) throw new FormatException("The value could not be parsed.");
        value = BigInteger.Zero;
        return false;
    }

    private static bool IsParseWhitespace(char c) => c == ' ' || c is >= '\t' and <= '\r';

    public static BigInteger Read(ReadOnlySpan<byte> input, bool unsigned, bool big)
    {
        if (input.IsEmpty) return BigInteger.Zero;
        int top = big ? 0 : input.Length - 1;
        int length = checked(input.Length + (unsigned && (input[top] & 128) != 0 ? 1 : 0));
        var bytes = new byte[length];
        if (!big) input.CopyTo(bytes);
        else for (int i = 0; i < input.Length; i++) bytes[i] = input[input.Length - 1 - i];
        return new BigInteger(bytes);
    }

    public static byte[] ToByteArray(BigInteger value, bool unsigned, bool big)
    {
        if (unsigned && value.Sign < 0)
            throw new OverflowException("Negative values do not have an unsigned representation.");
        var bytes = value.ToByteArray();
        if (unsigned && bytes.Length > 1 && bytes[bytes.Length - 1] == 0)
            Array.Resize(ref bytes, bytes.Length - 1);
        if (big) Array.Reverse(bytes);
        return bytes;
    }

    public static bool TryWriteGeneric(BigInteger value, Span<byte> output, bool big, out int count)
    {
        count = 0;
        int length = GenericByteCount(value);
        if (output.Length < length) return false;
        byte[] bytes = value.ToByteArray();
        byte fill = value.Sign < 0 ? (byte)255 : (byte)0;
        for (int i = 0; i < length; i++)
            output[big ? length - 1 - i : i] = i < bytes.Length ? bytes[i] : fill;
        count = length;
        return true;
    }
}
