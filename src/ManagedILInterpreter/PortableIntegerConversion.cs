using System;

namespace ManagedILInterpreter;

internal static class PortableIntegerConversion
{
    private static ulong Mask(int width) => ulong.MaxValue >> (64 - width);

    public static ulong FromSigned(long value, int width, bool targetUnsigned, bool overflow)
    {
        if (overflow && targetUnsigned && (value < 0 || (ulong)value > Mask(width)))
            throw new OverflowException();
        if (overflow && !targetUnsigned && width < 64)
        {
            long half = 1L << (width - 1);
            if (value < -half || value >= half)
                throw new OverflowException();
        }
        return unchecked((ulong)value) & Mask(width);
    }

    public static ulong FromUnsigned(ulong value, int width, bool targetUnsigned, bool overflow)
    {
        if (overflow && value > Mask(targetUnsigned ? width : width - 1))
            throw new OverflowException();
        return value & Mask(width);
    }

    public static ulong FromFloat(double value, int width, bool targetUnsigned, bool overflow)
    {
        double integral = Math.Truncate(value);
        if (double.IsNaN(integral))
        {
            if (overflow) throw new OverflowException();
            return 0;
        }

        // Unchecked narrowing of a floating-point CIL operand goes through an I4 slot.
        if (!overflow && width < 32)
            return FromFloat(integral, 32, false, false) & Mask(width);

        if (targetUnsigned)
        {
            var limit = width == 64 ? 18446744073709551616d : (double)(1UL << width);
            if (integral < 0 || integral >= limit)
            {
                if (overflow) throw new OverflowException();
                return integral < 0 ? 0 : Mask(width);
            }

            const double signedLimit = 9223372036854775808d;
            return integral >= signedLimit
                ? (1UL << 63) | (ulong)(long)(integral - signedLimit)
                : (ulong)(long)integral;
        }

        ulong sign = 1UL << (width - 1);
        double signedHalf = sign;
        if (integral < -signedHalf || integral >= signedHalf)
        {
            if (overflow) throw new OverflowException();
            return integral < 0 ? sign : sign - 1;
        }

        return unchecked((ulong)(long)integral) & Mask(width);
    }
}
