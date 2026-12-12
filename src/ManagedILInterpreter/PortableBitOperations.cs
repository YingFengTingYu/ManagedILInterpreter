#if NETSTANDARD2_0
global using BitOperations = ManagedILInterpreter.PortableBitOperations;
#endif

using System;

namespace ManagedILInterpreter;

internal static class PortableBitOperations
{
    public static bool IsPow2(int value) => value > 0 && IsPow2((uint)value);
    public static bool IsPow2(long value) => value > 0 && IsPow2((ulong)value);
    public static bool IsPow2(nint value) => value > 0 && IsPow2((nuint)value);
    public static bool IsPow2(uint value) => IsPow2((ulong)value);
    public static bool IsPow2(ulong value) => value != 0 && (value & (value - 1)) == 0;
    public static bool IsPow2(nuint value) => IsPow2((ulong)value);

    public static int LeadingZeroCount(uint value) => LeadingZeroCount((ulong)value) - 32;
    public static int LeadingZeroCount(nuint value) => IntPtr.Size == 4 ? LeadingZeroCount((uint)value) : LeadingZeroCount((ulong)value);
    public static int LeadingZeroCount(ulong value)
    {
        if (value == 0) return 64;
        int zeros = 0;
        if (value <= uint.MaxValue) { zeros += 32; value <<= 32; }
        if ((value >> 48) == 0) { zeros += 16; value <<= 16; }
        if ((value >> 56) == 0) { zeros += 8; value <<= 8; }
        if ((value >> 60) == 0) { zeros += 4; value <<= 4; }
        if ((value >> 62) == 0) { zeros += 2; value <<= 2; }
        return zeros + ((value >> 63) == 0 ? 1 : 0);
    }

    public static int Log2(uint value) => 31 - LeadingZeroCount(value | 1);
    public static int Log2(ulong value) => 63 - LeadingZeroCount(value | 1);
    public static int Log2(nuint value) => Log2((ulong)value);

    public static int PopCount(uint value) => PopCount((ulong)value);
    public static int PopCount(nuint value) => PopCount((ulong)value);
    public static int PopCount(ulong value)
    {
        unchecked
        {
            value -= (value >> 1) & 0x5555555555555555UL;
            value = (value & 0x3333333333333333UL) + ((value >> 2) & 0x3333333333333333UL);
            value = (value + (value >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
            return (int)((value * 0x0101010101010101UL) >> 56);
        }
    }

    public static uint RotateLeft(uint value, int offset) => (value << offset) | (value >> unchecked(-offset));
    public static ulong RotateLeft(ulong value, int offset) => (value << offset) | (value >> unchecked(-offset));
    public static nuint RotateLeft(nuint value, int offset) =>
        IntPtr.Size == 4 ? RotateLeft((uint)value, offset) : (nuint)RotateLeft((ulong)value, offset);
    public static uint RotateRight(uint value, int offset) => RotateLeft(value, unchecked(-offset));
    public static ulong RotateRight(ulong value, int offset) => RotateLeft(value, unchecked(-offset));
    public static nuint RotateRight(nuint value, int offset) => RotateLeft(value, unchecked(-offset));

    public static uint RoundUpToPowerOf2(uint value) => unchecked((uint)RoundUpToPowerOf2((ulong)value));
    public static nuint RoundUpToPowerOf2(nuint value) =>
        IntPtr.Size == 4 ? RoundUpToPowerOf2((uint)value) : (nuint)RoundUpToPowerOf2((ulong)value);
    public static ulong RoundUpToPowerOf2(ulong value)
    {
        if (value == 0) return 0;
        int shift = 64 - LeadingZeroCount(value - 1);
        return shift == 64 ? 0 : 1UL << shift;
    }

    public static int TrailingZeroCount(uint value) => value == 0 ? 32 : TrailingZeroCount((ulong)value);
    public static int TrailingZeroCount(nuint value) => IntPtr.Size == 4 ? TrailingZeroCount((uint)value) : TrailingZeroCount((ulong)value);
    public static int TrailingZeroCount(ulong value) => value == 0 ? 64 : Log2(value & unchecked(0UL - value));
    public static int TrailingZeroCount(int value) => TrailingZeroCount(unchecked((uint)value));
    public static int TrailingZeroCount(long value) => TrailingZeroCount(unchecked((ulong)value));
    public static int TrailingZeroCount(nint value) => TrailingZeroCount(unchecked((nuint)value));
}
