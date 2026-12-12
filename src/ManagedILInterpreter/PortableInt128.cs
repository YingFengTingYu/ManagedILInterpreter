using System;
using System.Numerics;

namespace ManagedILInterpreter;

// Integer operations use the same two's-complement bit layout independently
// of the host BCL. BigInteger is only needed for wide multiply/divide and
// constructing checked results; common bit, comparison, add and shift paths
// stay in two machine words.
internal readonly struct PortableWideWord(ulong upper, ulong lower)
{
    internal readonly ulong Low = lower;
    internal readonly ulong High = upper;
    private static readonly BigInteger WordMask = ulong.MaxValue;
    internal static readonly BigInteger Modulus = BigInteger.One << 128;
    internal static readonly BigInteger MaxUnsigned = Modulus - 1;
    internal static readonly BigInteger MinSigned = -(Modulus >> 1);
    internal static readonly BigInteger MaxSigned = (Modulus >> 1) - 1;

    internal bool IsNegative => (long)High < 0;
    internal BigInteger UnsignedValue => ((BigInteger)High << 64) | Low;
    internal BigInteger SignedValue => ((BigInteger)(long)High << 64) | Low;
    internal bool IsZero => (High | Low) == 0;

    internal static PortableWideWord FromBig(BigInteger value)
    {
        return new((ulong)((value >> 64) & WordMask), (ulong)(value & WordMask));
    }

    internal static double ToRoundedDouble(BigInteger value)
    {
        if (value.IsZero)
            return 0;
        var magnitude = BigInteger.Abs(value);
        var word = FromBig(magnitude);
        int shift = Math.Max(0, 128 - word.LeadingZeroCount - 53);
        var leading = magnitude >> shift;
        if (shift > 0)
        {
            var midpoint = BigInteger.One << (shift - 1);
            var discarded = magnitude - (leading << shift);
            if (discarded > midpoint || discarded == midpoint && !leading.IsEven)
                leading += BigInteger.One;
        }
        double absolute = (double)(ulong)leading * BitConverter.Int64BitsToDouble((1023L + shift) << 52);
        return value.Sign < 0 ? -absolute : absolute;
    }

    internal static PortableWideWord Add(PortableWideWord left, PortableWideWord right)
    {
        ulong low = unchecked(left.Low + right.Low);
        return new(unchecked(left.High + right.High + (low < left.Low ? 1UL : 0)), low);
    }

    internal static PortableWideWord Subtract(PortableWideWord left, PortableWideWord right)
    {
        ulong low = unchecked(left.Low - right.Low);
        return new(unchecked(left.High - right.High - (left.Low < right.Low ? 1UL : 0)), low);
    }

    internal static PortableWideWord ShiftLeft(PortableWideWord word, int count)
    {
        count &= 127;
        if (count == 0) return word;
        if (count >= 64) return new(word.Low << (count - 64), 0);
        return new((word.High << count) | (word.Low >> (64 - count)), word.Low << count);
    }

    internal static PortableWideWord ShiftRight(PortableWideWord word, int count, bool signed)
    {
        count &= 127;
        if (count == 0) return word;
        ulong top = signed ? unchecked((ulong)((long)word.High >> (count & 63))) : word.High >> (count & 63);
        if (count >= 64) return new(signed && word.IsNegative ? ulong.MaxValue : 0, top);
        return new(top, (word.Low >> count) | (word.High << (64 - count)));
    }

    internal static int CompareUnsigned(PortableWideWord left, PortableWideWord right) =>
        left.High != right.High ? left.High.CompareTo(right.High) : left.Low.CompareTo(right.Low);

    internal static int CompareSigned(PortableWideWord left, PortableWideWord right) =>
        left.High != right.High ? ((long)left.High).CompareTo((long)right.High) : left.Low.CompareTo(right.Low);

    internal int LeadingZeroCount => High == 0 ? 64 + LeadingZeros(Low) : LeadingZeros(High);
    internal int TrailingZeroCount => Low == 0 ? 64 + TrailingZeros(High) : TrailingZeros(Low);
    internal int PopulationCount => CountBits(High) + CountBits(Low);

    private static int LeadingZeros(ulong x)
    {
        if (x == 0) return 64;
        int n = 0;
        if (x <= uint.MaxValue) { n += 32; x <<= 32; }
        if ((x >> 48) == 0) { n += 16; x <<= 16; }
        if ((x >> 56) == 0) { n += 8; x <<= 8; }
        if ((x >> 60) == 0) { n += 4; x <<= 4; }
        if ((x >> 62) == 0) { n += 2; x <<= 2; }
        return n + ((x >> 63) == 0 ? 1 : 0);
    }
    private static int TrailingZeros(ulong x) => x == 0 ? 64 : 63 - LeadingZeros(x & unchecked(0UL - x));
    private static int CountBits(ulong x)
    {
        unchecked
        {
            x -= (x >> 1) & 0x5555555555555555;
            x = (x & 0x3333333333333333) + ((x >> 2) & 0x3333333333333333);
            x = (x + (x >> 4)) & 0x0f0f0f0f0f0f0f0f;
            return (int)((x * 0x0101010101010101) >> 56);
        }
    }
}

internal readonly partial struct PortableInt128 : IEquatable<PortableInt128>, IComparable<PortableInt128>, IComparable
{
    private readonly PortableWideWord bits;
    public PortableInt128(ulong upper, ulong lower) => bits = new(upper, lower);
    private PortableInt128(PortableWideWord bits) => this.bits = bits;
    internal ulong High => bits.High;
    internal ulong Low => bits.Low;
    internal BigInteger Value => bits.SignedValue;
    internal static PortableInt128 Wrap(BigInteger value) => new(PortableWideWord.FromBig(value));
    internal static PortableInt128 Checked(BigInteger value)
    {
        if (value < PortableWideWord.MinSigned || value > PortableWideWord.MaxSigned)
            throw new OverflowException();
        return Wrap(value);
    }

    public static PortableInt128 Zero => default;
    public static PortableInt128 One => new(0, 1);
    public static PortableInt128 MinValue => new(1UL << 63, 0);
    public static PortableInt128 MaxValue => new(long.MaxValue, ulong.MaxValue);

    public override string ToString() =>
        PortableNumericFormatting.FormatWide(Value, null, System.Globalization.NumberFormatInfo.CurrentInfo);
    int IComparable.CompareTo(object? value) => value is null ? 1 : value is PortableInt128 other ?
        CompareTo(other) : throw new ArgumentException("Object must be of type Int128.");

    public int CompareTo(PortableInt128 value) => PortableWideWord.CompareSigned(bits, value.bits);
    public bool Equals(PortableInt128 other) => this == other;
    public override bool Equals(object? obj) => obj is PortableInt128 other && Equals(other);
    public override int GetHashCode()
    {
        // The guest wrapper does not set a process-specific hash seed.
        // Use the host's pair HashCode on modern builds; old hosts may pick a different seed.
        return HashCode.Combine(Low, High);
    }

    public static bool operator ==(PortableInt128 left, PortableInt128 right) => left.High == right.High && left.Low == right.Low;
    public static bool operator !=(PortableInt128 left, PortableInt128 right) => !(left == right);
    public static bool operator <(PortableInt128 left, PortableInt128 right) => left.CompareTo(right) < 0;
    public static bool operator >(PortableInt128 left, PortableInt128 right) => left.CompareTo(right) > 0;
    public static bool operator <=(PortableInt128 left, PortableInt128 right) => left.CompareTo(right) <= 0;
    public static bool operator >=(PortableInt128 left, PortableInt128 right) => left.CompareTo(right) >= 0;

    public static PortableInt128 operator +(PortableInt128 left, PortableInt128 right) => new(PortableWideWord.Add(left.bits, right.bits));
    public static PortableInt128 operator -(PortableInt128 left, PortableInt128 right) => new(PortableWideWord.Subtract(left.bits, right.bits));
    public static PortableInt128 operator *(PortableInt128 left, PortableInt128 right) => Wrap(left.Value * right.Value);
    public static PortableInt128 operator /(PortableInt128 left, PortableInt128 right) => Checked(left.Value / right.Value);
    public static PortableInt128 operator %(PortableInt128 left, PortableInt128 right)
    {
        if (left == MinValue && right == NegativeOne) throw new OverflowException();
        return Wrap(left.Value % right.Value);
    }
    public static PortableInt128 operator +(PortableInt128 value) => value;
    public static PortableInt128 operator -(PortableInt128 value) => Zero - value;
    public static PortableInt128 operator ++(PortableInt128 value) => value + One;
    public static PortableInt128 operator --(PortableInt128 value) => value - One;

    public static PortableInt128 operator checked +(PortableInt128 left, PortableInt128 right) => Add(left, right, true);
    public static PortableInt128 operator checked -(PortableInt128 left, PortableInt128 right) => Checked(left.Value - right.Value);
    public static PortableInt128 operator checked *(PortableInt128 left, PortableInt128 right) => Checked(left.Value * right.Value);
    public static PortableInt128 operator checked /(PortableInt128 left, PortableInt128 right) => left / right;
    public static PortableInt128 operator checked -(PortableInt128 value) => checked(Zero - value);
    public static PortableInt128 operator checked ++(PortableInt128 value) => checked(value + One);
    public static PortableInt128 operator checked --(PortableInt128 value) => checked(value - One);

    public static PortableInt128 operator &(PortableInt128 left, PortableInt128 right) => new(left.High & right.High, left.Low & right.Low);
    public static PortableInt128 operator |(PortableInt128 left, PortableInt128 right) => new(left.High | right.High, left.Low | right.Low);
    public static PortableInt128 operator ^(PortableInt128 left, PortableInt128 right) => new(left.High ^ right.High, left.Low ^ right.Low);
    public static PortableInt128 operator ~(PortableInt128 value) => new(~value.High, ~value.Low);
    public static PortableInt128 operator <<(PortableInt128 value, int shiftAmount) => new(PortableWideWord.ShiftLeft(value.bits, shiftAmount));
    public static PortableInt128 operator >>(PortableInt128 value, int shiftAmount) => new(PortableWideWord.ShiftRight(value.bits, shiftAmount, signed: true));
    public static PortableInt128 operator >>>(PortableInt128 value, int shiftAmount) => new(PortableWideWord.ShiftRight(value.bits, shiftAmount, signed: false));

    public static PortableInt128 Min(PortableInt128 x, PortableInt128 y) => x <= y ? x : y;
    public static PortableInt128 Max(PortableInt128 x, PortableInt128 y) => x >= y ? x : y;
    public static PortableInt128 Clamp(PortableInt128 value, PortableInt128 min, PortableInt128 max) => min > max
        ? throw new ArgumentException("The minimum cannot be greater than the maximum.")
        : Min(Max(value, min), max);
    public static bool IsEvenInteger(PortableInt128 value) => (value.Low & 1) == 0;
    public static bool IsOddInteger(PortableInt128 value) => !IsEvenInteger(value);
    public static bool IsPow2(PortableInt128 value) => !value.bits.IsNegative && value.bits.PopulationCount == 1;
    public static int Sign(PortableInt128 value) => value.bits.IsZero ? 0 : value.bits.IsNegative ? -1 : 1;
    public static PortableInt128 LeadingZeroCount(PortableInt128 value) => new(0, (ulong)value.bits.LeadingZeroCount);
    public static PortableInt128 TrailingZeroCount(PortableInt128 value) => new(0, (ulong)value.bits.TrailingZeroCount);
    public static PortableInt128 PopCount(PortableInt128 value) => new(0, (ulong)value.bits.PopulationCount);
    public static PortableInt128 Log2(PortableInt128 value)
    {
        if (value.bits.IsNegative) throw new ArgumentOutOfRangeException(nameof(value), value, "Value must be non-negative.");
        return value.bits.IsZero ? Zero : new(0, (ulong)(127 - value.bits.LeadingZeroCount));
    }
    public static PortableInt128 RotateLeft(PortableInt128 value, int rotateAmount) => (value << rotateAmount) | (value >>> unchecked(-rotateAmount));
    public static PortableInt128 RotateRight(PortableInt128 value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
    public static PortableInt128 BigMul(PortableInt128 left, PortableInt128 right, out PortableInt128 lower)
    {
        var product = left.Value * right.Value;
        lower = Wrap(product);
        return Wrap(product >> 128);
    }
    public static (PortableInt128 Quotient, PortableInt128 Remainder) DivRem(PortableInt128 left, PortableInt128 right)
    {
        BigInteger quotient = BigInteger.DivRem(left.Value, right.Value, out var remainder);
        return (Checked(quotient), Wrap(remainder));
    }
    public static PortableInt128 NegativeOne => new(ulong.MaxValue, ulong.MaxValue);
    public static PortableInt128 Abs(PortableInt128 value) => IsNegative(value) ? checked(-value) : value;
    public static bool IsNegative(PortableInt128 value) => value.bits.IsNegative;
    public static bool IsPositive(PortableInt128 value) => !IsNegative(value);
    public static PortableInt128 CopySign(PortableInt128 value, PortableInt128 sign) =>
        IsNegative(value) == IsNegative(sign) ? value : checked(-value);
    public static PortableInt128 MaxMagnitude(PortableInt128 x, PortableInt128 y)
    {
        int order = BigInteger.Abs(x.Value).CompareTo(BigInteger.Abs(y.Value));
        return order > 0 ? x : order < 0 ? y : Max(x, y);
    }
    public static PortableInt128 MinMagnitude(PortableInt128 x, PortableInt128 y)
    {
        int order = BigInteger.Abs(x.Value).CompareTo(BigInteger.Abs(y.Value));
        return order < 0 ? x : order > 0 ? y : Min(x, y);
    }
    internal static PortableInt128 Add(PortableInt128 left, PortableInt128 right, bool checkOverflow)
    {
        var sum = left + right;
        if (checkOverflow && ((left.High ^ sum.High) & (right.High ^ sum.High) & (1UL << 63)) != 0)
            throw new OverflowException();
        return sum;
    }
}

internal readonly partial struct PortableUInt128 : IEquatable<PortableUInt128>, IComparable<PortableUInt128>, IComparable
{
    private readonly PortableWideWord bits;
    public PortableUInt128(ulong upper, ulong lower) => bits = new(upper, lower);
    private PortableUInt128(PortableWideWord bits) => this.bits = bits;
    internal ulong High => bits.High;
    internal ulong Low => bits.Low;
    internal BigInteger Value => bits.UnsignedValue;
    internal static PortableUInt128 Wrap(BigInteger value) => new(PortableWideWord.FromBig(value));
    internal static PortableUInt128 Checked(BigInteger value)
    {
        if (value < BigInteger.Zero || value > PortableWideWord.MaxUnsigned)
            throw new OverflowException();
        return Wrap(value);
    }

    public static PortableUInt128 Zero => default;
    public static PortableUInt128 One => new(0, 1);
    public static PortableUInt128 MinValue => Zero;
    public static PortableUInt128 MaxValue => new(ulong.MaxValue, ulong.MaxValue);

    public override string ToString() =>
        PortableNumericFormatting.FormatWide(Value, null, System.Globalization.NumberFormatInfo.CurrentInfo);
    int IComparable.CompareTo(object? value) => value is null ? 1 : value is PortableUInt128 other ?
        CompareTo(other) : throw new ArgumentException("Object must be of type UInt128.");

    public int CompareTo(PortableUInt128 value) => PortableWideWord.CompareUnsigned(bits, value.bits);
    public bool Equals(PortableUInt128 other) => this == other;
    public override bool Equals(object? obj) => obj is PortableUInt128 other && Equals(other);
    public override int GetHashCode()
    {
        // The guest wrapper does not set a process-specific hash seed.
        // Use the host's pair HashCode on modern builds; old hosts may pick a different seed.
        return HashCode.Combine(Low, High);
    }

    public static bool operator ==(PortableUInt128 left, PortableUInt128 right) => left.High == right.High && left.Low == right.Low;
    public static bool operator !=(PortableUInt128 left, PortableUInt128 right) => !(left == right);
    public static bool operator <(PortableUInt128 left, PortableUInt128 right) => left.CompareTo(right) < 0;
    public static bool operator >(PortableUInt128 left, PortableUInt128 right) => left.CompareTo(right) > 0;
    public static bool operator <=(PortableUInt128 left, PortableUInt128 right) => left.CompareTo(right) <= 0;
    public static bool operator >=(PortableUInt128 left, PortableUInt128 right) => left.CompareTo(right) >= 0;

    public static PortableUInt128 operator +(PortableUInt128 left, PortableUInt128 right) => new(PortableWideWord.Add(left.bits, right.bits));
    public static PortableUInt128 operator -(PortableUInt128 left, PortableUInt128 right) => new(PortableWideWord.Subtract(left.bits, right.bits));
    public static PortableUInt128 operator *(PortableUInt128 left, PortableUInt128 right) => Wrap(left.Value * right.Value);
    public static PortableUInt128 operator /(PortableUInt128 left, PortableUInt128 right) => Checked(left.Value / right.Value);
    public static PortableUInt128 operator %(PortableUInt128 left, PortableUInt128 right)
    {

        return Wrap(left.Value % right.Value);
    }
    public static PortableUInt128 operator +(PortableUInt128 value) => value;
    public static PortableUInt128 operator -(PortableUInt128 value) => Zero - value;
    public static PortableUInt128 operator ++(PortableUInt128 value) => value + One;
    public static PortableUInt128 operator --(PortableUInt128 value) => value - One;

    public static PortableUInt128 operator checked +(PortableUInt128 left, PortableUInt128 right) => Checked(left.Value + right.Value);
    public static PortableUInt128 operator checked -(PortableUInt128 left, PortableUInt128 right) => Checked(left.Value - right.Value);
    public static PortableUInt128 operator checked *(PortableUInt128 left, PortableUInt128 right) => Checked(left.Value * right.Value);
    public static PortableUInt128 operator checked /(PortableUInt128 left, PortableUInt128 right) => left / right;
    public static PortableUInt128 operator checked -(PortableUInt128 value) => checked(Zero - value);
    public static PortableUInt128 operator checked ++(PortableUInt128 value) => checked(value + One);
    public static PortableUInt128 operator checked --(PortableUInt128 value) => checked(value - One);

    public static PortableUInt128 operator &(PortableUInt128 left, PortableUInt128 right) => new(left.High & right.High, left.Low & right.Low);
    public static PortableUInt128 operator |(PortableUInt128 left, PortableUInt128 right) => new(left.High | right.High, left.Low | right.Low);
    public static PortableUInt128 operator ^(PortableUInt128 left, PortableUInt128 right) => new(left.High ^ right.High, left.Low ^ right.Low);
    public static PortableUInt128 operator ~(PortableUInt128 value) => new(~value.High, ~value.Low);
    public static PortableUInt128 operator <<(PortableUInt128 value, int shiftAmount) => new(PortableWideWord.ShiftLeft(value.bits, shiftAmount));
    public static PortableUInt128 operator >>(PortableUInt128 value, int shiftAmount) => new(PortableWideWord.ShiftRight(value.bits, shiftAmount, signed: false));
    public static PortableUInt128 operator >>>(PortableUInt128 value, int shiftAmount) => new(PortableWideWord.ShiftRight(value.bits, shiftAmount, signed: false));

    public static PortableUInt128 Min(PortableUInt128 x, PortableUInt128 y) => x <= y ? x : y;
    public static PortableUInt128 Max(PortableUInt128 x, PortableUInt128 y) => x >= y ? x : y;
    public static PortableUInt128 Clamp(PortableUInt128 value, PortableUInt128 min, PortableUInt128 max) => min > max
        ? throw new ArgumentException("The minimum cannot be greater than the maximum.")
        : Min(Max(value, min), max);
    public static bool IsEvenInteger(PortableUInt128 value) => (value.Low & 1) == 0;
    public static bool IsOddInteger(PortableUInt128 value) => !IsEvenInteger(value);
    public static bool IsPow2(PortableUInt128 value) => value.bits.PopulationCount == 1;
    public static int Sign(PortableUInt128 value) => value.bits.IsZero ? 0 : 1;
    public static PortableUInt128 LeadingZeroCount(PortableUInt128 value) => new(0, (ulong)value.bits.LeadingZeroCount);
    public static PortableUInt128 TrailingZeroCount(PortableUInt128 value) => new(0, (ulong)value.bits.TrailingZeroCount);
    public static PortableUInt128 PopCount(PortableUInt128 value) => new(0, (ulong)value.bits.PopulationCount);
    public static PortableUInt128 Log2(PortableUInt128 value)
    {

        return value.bits.IsZero ? Zero : new(0, (ulong)(127 - value.bits.LeadingZeroCount));
    }
    public static PortableUInt128 RotateLeft(PortableUInt128 value, int rotateAmount) => (value << rotateAmount) | (value >>> unchecked(-rotateAmount));
    public static PortableUInt128 RotateRight(PortableUInt128 value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
    public static PortableUInt128 BigMul(PortableUInt128 left, PortableUInt128 right, out PortableUInt128 lower)
    {
        var product = left.Value * right.Value;
        lower = Wrap(product);
        return Wrap(product >> 128);
    }
    public static (PortableUInt128 Quotient, PortableUInt128 Remainder) DivRem(PortableUInt128 left, PortableUInt128 right)
    {
        BigInteger quotient = BigInteger.DivRem(left.Value, right.Value, out var remainder);
        return (Checked(quotient), Wrap(remainder));
    }
}
