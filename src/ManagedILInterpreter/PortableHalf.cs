// IEEE binary16 storage and conversions, following the public System.Half
// behavior in .NET 10.0.0. See licenses/DotNetRuntime for upstream notices.
using System;

namespace ManagedILInterpreter;

internal readonly partial struct PortableHalf : IEquatable<PortableHalf>, IComparable<PortableHalf>, IComparable
{
    private const ushort SignMask = 0x8000;
    private const ushort Infinity = 0x7c00;
    private const ushort Fractions = 0x03ff;
    private readonly ushort raw;

    private PortableHalf(ushort bits) => raw = bits;

    internal static PortableHalf FromBits(ushort bits) => new(bits);
    internal ushort Bits => raw;
    private int Magnitude => raw & 0x7fff;

    public static PortableHalf E => new(0x4170);
    public static PortableHalf Epsilon => new(1);
    public static PortableHalf MaxValue => new(0x7bff);
    public static PortableHalf MinValue => new(0xfbff);
    public static PortableHalf MultiplicativeIdentity => One;
    public static PortableHalf NaN => new(0xfe00);
    public static PortableHalf NegativeInfinity => new(0xfc00);
    public static PortableHalf NegativeOne => new(0xbc00);
    public static PortableHalf NegativeZero => new(SignMask);
    public static PortableHalf One => new(0x3c00);
    public static PortableHalf Pi => new(0x4248);
    public static PortableHalf PositiveInfinity => new(Infinity);
    public static PortableHalf Tau => new(0x4648);
    public static PortableHalf Zero => default;

    public static bool IsFinite(PortableHalf value) => value.Magnitude < Infinity;
    public static bool IsInfinity(PortableHalf value) => value.Magnitude == Infinity;
    public static bool IsNaN(PortableHalf value) => value.Magnitude > Infinity;
    public static bool IsNegative(PortableHalf value) => (value.raw & SignMask) != 0;
    public static bool IsNegativeInfinity(PortableHalf value) => value.raw == (SignMask | Infinity);
    public static bool IsNormal(PortableHalf value) => value.Magnitude >= 0x400 && IsFinite(value);
    public static bool IsPositive(PortableHalf value) => !IsNegative(value);
    public static bool IsPositiveInfinity(PortableHalf value) => value.raw == Infinity;
    public static bool IsRealNumber(PortableHalf value) => !IsNaN(value);
    public static bool IsSubnormal(PortableHalf value) => value.Magnitude is > 0 and < 0x400;
    public static bool IsInteger(PortableHalf value) => IsFinite(value) && Math.Truncate((double)value) == (double)value;
    public static bool IsEvenInteger(PortableHalf value) => IsInteger(value) && (float)value % 2f == 0;
    public static bool IsOddInteger(PortableHalf value) => IsInteger(value) && (float)value % 2f != 0;
    public static bool IsPow2(PortableHalf value)
    {
        int magnitude = value.Magnitude;
        if (IsNegative(value) || magnitude == 0 || magnitude >= Infinity)
            return false;
        return magnitude >= 0x400 ? (magnitude & Fractions) == 0 : (magnitude & (magnitude - 1)) == 0;
    }

    public static PortableHalf Abs(PortableHalf value) => new((ushort)value.Magnitude);
    public static PortableHalf CopySign(PortableHalf value, PortableHalf sign) => new((ushort)(value.Magnitude | (sign.raw & SignMask)));
    public static PortableHalf BitIncrement(PortableHalf x) => Next(x, up: true);
    public static PortableHalf BitDecrement(PortableHalf x) => Next(x, up: false);
    public static int Sign(PortableHalf value) => Math.Sign((float)value);

    public static PortableHalf Ceiling(PortableHalf x) => CopySign((PortableHalf)Math.Ceiling((double)x), x);
    public static PortableHalf Floor(PortableHalf x) => CopySign((PortableHalf)Math.Floor((double)x), x);
    public static PortableHalf Truncate(PortableHalf x) => CopySign((PortableHalf)Math.Truncate((double)x), x);
    public static PortableHalf Clamp(PortableHalf value, PortableHalf min, PortableHalf max)
    {
        if (min > max)
            throw new ArgumentException("The minimum cannot be greater than the maximum.");
        static PortableHalf Select(PortableHalf a, PortableHalf b, bool maximum)
        {
            if (IsNaN(a)) return a;
            if (IsNaN(b)) return b;
            if (a == b) return maximum ? (IsNegative(a) ? b : a) : (IsNegative(a) ? a : b);
            return (maximum ? a > b : a < b) ? a : b;
        }
        return (PortableHalf)(float)Select(Select(value, min, maximum: true), max, maximum: false);
    }

    public static int ILogB(PortableHalf x)
    {
        int magnitude = x.Magnitude;
        if (magnitude == 0) return int.MinValue;
        if (magnitude >= Infinity) return int.MaxValue;
        if (magnitude >= 0x400) return (magnitude >> 10) - 15;
        int exponent = -30; // Match the pinned Half.ILogB 32-bit leading-zero adjustment.
        while (magnitude < 0x400)
        {
            magnitude <<= 1;
            exponent--;
        }
        return exponent;
    }

    public static PortableHalf ScaleB(PortableHalf x, int n)
    {
        if (IsNaN(x)) return new((ushort)(x.raw | 0x200));
        if (IsInfinity(x) || x.Magnitude == 0) return x;
        if (n > 128) return CopySign(PositiveInfinity, x);
        if (n < -128) return CopySign(Zero, x);
        double scale = BitConverter.Int64BitsToDouble((1023L + n) << 52);
        return (PortableHalf)((double)x * scale);
    }

    private static PortableHalf Next(PortableHalf value, bool up)
    {
        int magnitude = value.Magnitude;
        bool negative = IsNegative(value);
        if (magnitude >= Infinity)
            return magnitude != Infinity || negative != up ? value : new((ushort)(value.raw - 1));
        if (magnitude == 0)
            return new(up ? (ushort)1 : (ushort)(SignMask | 1));
        return new((ushort)(value.raw + (negative != up ? 1 : -1)));
    }

    public override string ToString() =>
        PortableNumericFormatting.FormatHalf(this, null, System.Globalization.NumberFormatInfo.CurrentInfo);
    int IComparable.CompareTo(object? value) => value is null ? 1 : value is PortableHalf other ?
        CompareTo(other) : throw new ArgumentException("Object must be of type Half.");

    public int CompareTo(PortableHalf other) => ((float)this).CompareTo((float)other);
    public bool Equals(PortableHalf other) => this == other || IsNaN(this) && IsNaN(other);
    public override bool Equals(object? obj) => obj is PortableHalf other && Equals(other);
    public override int GetHashCode() => IsNaN(this) || Magnitude == 0 ? raw & Infinity : raw;

    public static PortableHalf operator +(PortableHalf left, PortableHalf right) => (PortableHalf)((float)left + (float)right);
    public static PortableHalf operator -(PortableHalf left, PortableHalf right) => (PortableHalf)((float)left - (float)right);
    public static PortableHalf operator *(PortableHalf left, PortableHalf right) => (PortableHalf)((float)left * (float)right);
    public static PortableHalf operator /(PortableHalf left, PortableHalf right) => (PortableHalf)((float)left / (float)right);
    public static PortableHalf operator %(PortableHalf left, PortableHalf right) => (PortableHalf)((float)left % (float)right);
    public static PortableHalf operator +(PortableHalf value) => value;
    public static PortableHalf operator -(PortableHalf value) => (PortableHalf)(-(float)value);
    public static PortableHalf operator ++(PortableHalf value) => value + One;
    public static PortableHalf operator --(PortableHalf value) => value - One;
    public static bool operator ==(PortableHalf left, PortableHalf right) => (float)left == (float)right;
    public static bool operator !=(PortableHalf left, PortableHalf right) => !(left == right);
    public static bool operator <(PortableHalf left, PortableHalf right) => (float)left < (float)right;
    public static bool operator >(PortableHalf left, PortableHalf right) => (float)left > (float)right;
    public static bool operator <=(PortableHalf left, PortableHalf right) => (float)left <= (float)right;
    public static bool operator >=(PortableHalf left, PortableHalf right) => (float)left >= (float)right;

    public static unsafe explicit operator PortableHalf(float value) => new(Narrow(*(uint*)&value, 23, 8));
    public static explicit operator PortableHalf(double value) => new(Narrow(unchecked((ulong)BitConverter.DoubleToInt64Bits(value)), 52, 11));
    public static unsafe explicit operator float(PortableHalf value)
    {
        uint bits = (uint)value.Widen(23, 8);
        return *(float*)&bits;
    }
    public static explicit operator double(PortableHalf value) =>
        BitConverter.Int64BitsToDouble(unchecked((long)value.Widen(52, 11)));

    private static ushort Narrow(ulong bits, int fractionBits, int exponentBits)
    {
        int exponentMask = (1 << exponentBits) - 1;
        int exponent = (int)(bits >> fractionBits) & exponentMask;
        ulong payload = bits & ((1UL << fractionBits) - 1);
        int sign = (bits & (1UL << (fractionBits + exponentBits))) != 0 ? SignMask : 0;
        if (exponent == exponentMask)
        {
            if (payload == 0)
                return (ushort)(sign | Infinity);
            return (ushort)(sign | Infinity | 0x0200 | (int)(payload >> (fractionBits - 10)));
        }

        int halfExponent = exponent - (exponentMask >> 1) + 15;
        if (halfExponent >= 31)
            return (ushort)(sign | Infinity);

        // All binary32/binary64 subnormals are smaller than half an epsilon.
        int shift = fractionBits - 10 + Math.Max(1 - halfExponent, 0);
        if (exponent == 0 || shift > fractionBits + 1)
            return (ushort)sign;

        ulong significand = (1UL << fractionBits) | payload;
        ulong rounded = significand >> shift;
        ulong midpoint = 1UL << (shift - 1);
        ulong lost = significand & ((midpoint << 1) - 1);
        if (lost > midpoint || lost == midpoint && (rounded & 1) != 0)
            rounded++;

        int magnitude = halfExponent <= 0 ? (int)rounded : ((halfExponent - 1) << 10) + (int)rounded;
        return (ushort)(sign | magnitude);
    }

    private ulong Widen(int fractionBits, int exponentBits)
    {
        ulong sign = IsNegative(this) ? 1UL << (fractionBits + exponentBits) : 0;
        int exponentMask = (1 << exponentBits) - 1;
        int encodedExponent = Magnitude >> 10;
        int fraction = raw & Fractions;
        int exponent;
        if (encodedExponent == 31)
        {
            exponent = exponentMask;
            if (fraction != 0)
                fraction |= 0x0200;
        }
        else if (encodedExponent == 0)
        {
            if (fraction == 0)
                return sign;
            int unbiasedExponent = -14;
            while (fraction < 0x0400)
            {
                fraction <<= 1;
                unbiasedExponent--;
            }
            fraction &= Fractions;
            exponent = unbiasedExponent + (exponentMask >> 1);
        }
        else
        {
            exponent = encodedExponent - 15 + (exponentMask >> 1);
        }

        return sign | ((ulong)exponent << fractionBits) | ((ulong)fraction << (fractionBits - 10));
    }
}
