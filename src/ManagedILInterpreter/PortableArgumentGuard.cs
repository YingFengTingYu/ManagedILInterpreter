using System;

namespace ManagedILInterpreter;

internal static class PortableArgumentGuard
{
    public static bool Check(object value, string? parameter, bool includeZero)
    {
        // IsNegative observes the IEEE sign bit, including signed zero and NaN.
        bool invalid = value switch
        {
            sbyte x => x < 0 || includeZero && x == 0,
            byte x => includeZero && x == 0,
            short x => x < 0 || includeZero && x == 0,
            ushort x => includeZero && x == 0,
            int x => x < 0 || includeZero && x == 0,
            uint x => includeZero && x == 0,
            long x => x < 0 || includeZero && x == 0,
            ulong x => includeZero && x == 0,
            nint x => x < 0 || includeZero && x == 0,
            nuint x => includeZero && x == 0,
            float x => PortableBitConverter.SingleToInt32Bits(x) < 0 || includeZero && x == 0,
            double x => BitConverter.DoubleToInt64Bits(x) < 0 || includeZero && x == 0,
            decimal x => decimal.GetBits(x)[3] < 0 || includeZero && x == 0,
            _ => throw new ArgumentException("Expected a supported numeric argument.", nameof(value))
        };
        if (invalid)
        {
            string predicate = includeZero ? "a non-negative and non-zero value" : "a non-negative value";
            throw new ArgumentOutOfRangeException(parameter, value, $"{parameter} ('{value}') must be {predicate}.");
        }
        return true;
    }
}
