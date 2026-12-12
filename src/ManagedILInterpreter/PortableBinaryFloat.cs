using System;
using System.Numerics;

namespace ManagedILInterpreter;

internal readonly struct PortableBinaryFloat
{
    internal static readonly PortableBinaryFloat Single = new(23, 8);
    internal static readonly PortableBinaryFloat Double = new(52, 11);

    private readonly int fractionBits;
    private readonly int bias;
    private readonly ulong signBit;
    private readonly ulong fractionMask;
    private readonly ulong infinity;

    private PortableBinaryFloat(int fractionBits, int exponentBits)
    {
        this.fractionBits = fractionBits;
        bias = (1 << (exponentBits - 1)) - 1;
        signBit = 1UL << (fractionBits + exponentBits);
        fractionMask = (1UL << fractionBits) - 1;
        infinity = (signBit - 1) & ~fractionMask;
    }

    internal ulong Next(ulong bits, bool increasing)
    {
        ulong magnitude = bits & ~signBit;
        bool negative = (bits & signBit) != 0;
        if (magnitude >= infinity)
            return magnitude != infinity || negative != increasing ? bits : bits - 1;
        if (magnitude == 0)
            return increasing ? 1 : signBit | 1;
        return negative != increasing ? bits + 1 : bits - 1;
    }

    internal ulong CopySign(ulong value, ulong sign) => (value & ~signBit) | (sign & signBit);

    internal int ILogB(ulong bits)
    {
        ulong magnitude = bits & ~signBit;
        if (magnitude == 0)
            return int.MinValue;
        if (magnitude >= infinity)
            return int.MaxValue;
        Decode(magnitude, out ulong significant, out int scale);
        return scale + PortableBitOperations.Log2(significant);
    }

    internal ulong ScaleB(ulong value, int exponent)
    {
        ulong magnitude = value & ~signBit;
        if (magnitude == 0 || magnitude == infinity)
            return value;
        if (magnitude > infinity)
            return QuietNaN(value);
        Decode(magnitude, out ulong significant, out int scale);
        if (exponent > 4096)
            return (value & signBit) | infinity;
        if (exponent < -4096)
            return value & signBit;
        return Encode(significant, scale + exponent, value & signBit);
    }

    internal ulong FusedMultiplyAdd(ulong x, ulong y, ulong z)
    {
        ulong ax = x & ~signBit, ay = y & ~signBit, az = z & ~signBit;
        ulong productSign = (x ^ y) & signBit;
        ulong addendSign = z & signBit;
        if (ax > infinity || ay > infinity || az > infinity)
            return QuietNaN(ax > infinity ? x : ay > infinity ? y : z);
        if (ax == infinity || ay == infinity)
        {
            if (ax == 0 || ay == 0 || az == infinity && productSign != addendSign)
                return QuietNaN(signBit | infinity);
            return productSign | infinity;
        }
        if (az == infinity)
            return z;
        if (ax == 0 || ay == 0)
            return az != 0 ? z : (productSign & addendSign);

        Decode(ax, out ulong sx, out int ex);
        Decode(ay, out ulong sy, out int ey);
        var product = (BigInteger)sx * sy;
        int productExponent = ex + ey;
        if (az == 0)
            return Encode(product, productExponent, productSign);

        Decode(az, out ulong sz, out int ez);
        // Align the unrounded integers and round only after addition. This
        // covers intermediate overflow/underflow and catastrophic cancellation.
        int common = Math.Min(ez, productExponent);
        product <<= productExponent - common;
        BigInteger addend = (BigInteger)sz << (ez - common);
        BigInteger exact = productSign == addendSign ? product + addend : product - addend;
        if (exact.IsZero)
            return 0;
        return exact.Sign < 0 ? Encode(-exact, common, productSign ^ signBit) : Encode(exact, common, productSign);
    }

    private ulong QuietNaN(ulong bits) => bits | (1UL << (fractionBits - 1));

    private void Decode(ulong magnitude, out ulong significand, out int scale)
    {
        int encoded = (int)(magnitude >> fractionBits);
        var trailing = magnitude & fractionMask;
        significand = encoded == 0 ? trailing : trailing | (1UL << fractionBits);
        scale = (encoded == 0 ? 1 : encoded) - bias - fractionBits;
    }

    private ulong Encode(BigInteger positive, int scale, ulong sign)
    {
        int minimumExponent = 1 - bias, length = BitLength(positive);
        int exponent = Math.Max(length - 1 + scale, minimumExponent);
        if (exponent > bias)
            return sign | infinity;
        int shift = exponent - fractionBits - scale;
        if (shift > length)
            return sign;
        var rounded = shift > 0 ? positive >> shift : positive << -shift;
        if (shift > 0)
        {
            var midpoint = BigInteger.One << (shift - 1);
            var fraction = positive - (rounded << shift);
            if (fraction > midpoint || fraction == midpoint && !rounded.IsEven)
                rounded += BigInteger.One;
        }
        var value = (ulong)rounded;
        var hidden = 1UL << fractionBits;
        if (value == 2 * hidden)
        {
            value = hidden;
            exponent++;
        }
        if (exponent > bias)
            return sign | infinity;
        if (exponent == minimumExponent && value < hidden)
            return sign | value;
        return sign | ((ulong)(exponent + bias) << fractionBits) | (value & fractionMask);
    }

    private static int BitLength(BigInteger value)
    {
        if (value <= ulong.MaxValue)
            return PortableBitOperations.Log2((ulong)value) + 1;
        var bytes = value.ToByteArray();
        int last = bytes.Length - 1;
        if (bytes[last] == 0)
            last--;
        return last * 8 + PortableBitOperations.Log2((uint)bytes[last]) + 1;
    }
}
