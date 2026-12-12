using System;

namespace ManagedILInterpreter.PortableScalar;

internal static class SByteBits
{
    private static ulong Word(sbyte value) => unchecked((byte)value);
    public static bool IsPow2(sbyte value) => value > 0 && PortableBitOperations.IsPow2(Word(value));
    public static sbyte LeadingZeroCount(sbyte value) => (sbyte)(PortableBitOperations.LeadingZeroCount(Word(value)) - 56);
    public static sbyte PopCount(sbyte value) => (sbyte)PortableBitOperations.PopCount(Word(value));
    public static sbyte TrailingZeroCount(sbyte value) => value == 0 ? (sbyte)8 : (sbyte)PortableBitOperations.TrailingZeroCount(Word(value));
    public static sbyte Log2(sbyte value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), value, $"{nameof(value)} ({value}) must be a non-negative value.");
        return (sbyte)PortableBitOperations.Log2(Word(value));
    }
    public static sbyte RotateLeft(sbyte value, int rotateAmount)
    {
        int shift = rotateAmount & 7;
        ulong word = Word(value);
        return unchecked((sbyte)((word << shift) | (word >> (unchecked(-shift) & 7))));
    }
    public static sbyte RotateRight(sbyte value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class ByteBits
{
    private static ulong Word(byte value) => unchecked((byte)value);
    public static bool IsPow2(byte value) => PortableBitOperations.IsPow2(Word(value));
    public static byte LeadingZeroCount(byte value) => (byte)(PortableBitOperations.LeadingZeroCount(Word(value)) - 56);
    public static byte PopCount(byte value) => (byte)PortableBitOperations.PopCount(Word(value));
    public static byte TrailingZeroCount(byte value) => value == 0 ? (byte)8 : (byte)PortableBitOperations.TrailingZeroCount(Word(value));
    public static byte Log2(byte value)
    {

        return (byte)PortableBitOperations.Log2(Word(value));
    }
    public static byte RotateLeft(byte value, int rotateAmount)
    {
        int shift = rotateAmount & 7;
        ulong word = Word(value);
        return unchecked((byte)((word << shift) | (word >> (unchecked(-shift) & 7))));
    }
    public static byte RotateRight(byte value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class Int16Bits
{
    private static ulong Word(short value) => unchecked((ushort)value);
    public static bool IsPow2(short value) => value > 0 && PortableBitOperations.IsPow2(Word(value));
    public static short LeadingZeroCount(short value) => (short)(PortableBitOperations.LeadingZeroCount(Word(value)) - 48);
    public static short PopCount(short value) => (short)PortableBitOperations.PopCount(Word(value));
    public static short TrailingZeroCount(short value) => value == 0 ? (short)16 : (short)PortableBitOperations.TrailingZeroCount(Word(value));
    public static short Log2(short value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), value, $"{nameof(value)} ({value}) must be a non-negative value.");
        return (short)PortableBitOperations.Log2(Word(value));
    }
    public static short RotateLeft(short value, int rotateAmount)
    {
        int shift = rotateAmount & 15;
        ulong word = Word(value);
        return unchecked((short)((word << shift) | (word >> (unchecked(-shift) & 15))));
    }
    public static short RotateRight(short value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class UInt16Bits
{
    private static ulong Word(ushort value) => unchecked((ushort)value);
    public static bool IsPow2(ushort value) => PortableBitOperations.IsPow2(Word(value));
    public static ushort LeadingZeroCount(ushort value) => (ushort)(PortableBitOperations.LeadingZeroCount(Word(value)) - 48);
    public static ushort PopCount(ushort value) => (ushort)PortableBitOperations.PopCount(Word(value));
    public static ushort TrailingZeroCount(ushort value) => value == 0 ? (ushort)16 : (ushort)PortableBitOperations.TrailingZeroCount(Word(value));
    public static ushort Log2(ushort value)
    {

        return (ushort)PortableBitOperations.Log2(Word(value));
    }
    public static ushort RotateLeft(ushort value, int rotateAmount)
    {
        int shift = rotateAmount & 15;
        ulong word = Word(value);
        return unchecked((ushort)((word << shift) | (word >> (unchecked(-shift) & 15))));
    }
    public static ushort RotateRight(ushort value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class Int32Bits
{
    private static ulong Word(int value) => unchecked((uint)value);
    public static bool IsPow2(int value) => value > 0 && PortableBitOperations.IsPow2(Word(value));
    public static int LeadingZeroCount(int value) => (int)(PortableBitOperations.LeadingZeroCount(Word(value)) - 32);
    public static int PopCount(int value) => (int)PortableBitOperations.PopCount(Word(value));
    public static int TrailingZeroCount(int value) => value == 0 ? (int)32 : (int)PortableBitOperations.TrailingZeroCount(Word(value));
    public static int Log2(int value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), value, $"{nameof(value)} ({value}) must be a non-negative value.");
        return (int)PortableBitOperations.Log2(Word(value));
    }
    public static int RotateLeft(int value, int rotateAmount)
    {
        int shift = rotateAmount & 31;
        ulong word = Word(value);
        return unchecked((int)((word << shift) | (word >> (unchecked(-shift) & 31))));
    }
    public static int RotateRight(int value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class UInt32Bits
{
    private static ulong Word(uint value) => unchecked((uint)value);
    public static bool IsPow2(uint value) => PortableBitOperations.IsPow2(Word(value));
    public static uint LeadingZeroCount(uint value) => (uint)(PortableBitOperations.LeadingZeroCount(Word(value)) - 32);
    public static uint PopCount(uint value) => (uint)PortableBitOperations.PopCount(Word(value));
    public static uint TrailingZeroCount(uint value) => value == 0 ? (uint)32 : (uint)PortableBitOperations.TrailingZeroCount(Word(value));
    public static uint Log2(uint value)
    {

        return (uint)PortableBitOperations.Log2(Word(value));
    }
    public static uint RotateLeft(uint value, int rotateAmount)
    {
        int shift = rotateAmount & 31;
        ulong word = Word(value);
        return unchecked((uint)((word << shift) | (word >> (unchecked(-shift) & 31))));
    }
    public static uint RotateRight(uint value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class Int64Bits
{
    private static ulong Word(long value) => unchecked((ulong)value);
    public static bool IsPow2(long value) => value > 0 && PortableBitOperations.IsPow2(Word(value));
    public static long LeadingZeroCount(long value) => (long)(PortableBitOperations.LeadingZeroCount(Word(value)) - 0);
    public static long PopCount(long value) => (long)PortableBitOperations.PopCount(Word(value));
    public static long TrailingZeroCount(long value) => value == 0 ? (long)64 : (long)PortableBitOperations.TrailingZeroCount(Word(value));
    public static long Log2(long value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), value, $"{nameof(value)} ({value}) must be a non-negative value.");
        return (long)PortableBitOperations.Log2(Word(value));
    }
    public static long RotateLeft(long value, int rotateAmount)
    {
        int shift = rotateAmount & 63;
        ulong word = Word(value);
        return unchecked((long)((word << shift) | (word >> (unchecked(-shift) & 63))));
    }
    public static long RotateRight(long value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class UInt64Bits
{
    private static ulong Word(ulong value) => unchecked((ulong)value);
    public static bool IsPow2(ulong value) => PortableBitOperations.IsPow2(Word(value));
    public static ulong LeadingZeroCount(ulong value) => (ulong)(PortableBitOperations.LeadingZeroCount(Word(value)) - 0);
    public static ulong PopCount(ulong value) => (ulong)PortableBitOperations.PopCount(Word(value));
    public static ulong TrailingZeroCount(ulong value) => value == 0 ? (ulong)64 : (ulong)PortableBitOperations.TrailingZeroCount(Word(value));
    public static ulong Log2(ulong value)
    {

        return (ulong)PortableBitOperations.Log2(Word(value));
    }
    public static ulong RotateLeft(ulong value, int rotateAmount)
    {
        int shift = rotateAmount & 63;
        ulong word = Word(value);
        return unchecked((ulong)((word << shift) | (word >> (unchecked(-shift) & 63))));
    }
    public static ulong RotateRight(ulong value, int rotateAmount) => RotateLeft(value, unchecked(-rotateAmount));
}

internal static class CharBits
{
    public static bool IsAscii(char c) => c <= '\u007f';
    public static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
    public static bool IsAsciiHexDigit(char c) => IsAsciiHexDigitLower(c) || IsAsciiHexDigitUpper(c);
    public static bool IsAsciiHexDigitLower(char c) => IsAsciiDigit(c) || c is >= 'a' and <= 'f';
    public static bool IsAsciiHexDigitUpper(char c) => IsAsciiDigit(c) || c is >= 'A' and <= 'F';
    public static bool IsAsciiLetter(char c) => IsAsciiLetterLower(c) || IsAsciiLetterUpper(c);
    public static bool IsAsciiLetterLower(char c) => c is >= 'a' and <= 'z';
    public static bool IsAsciiLetterUpper(char c) => c is >= 'A' and <= 'Z';
    public static bool IsAsciiLetterOrDigit(char c) => IsAsciiLetter(c) || IsAsciiDigit(c);
}

internal static class SingleBits
{
    public static bool IsFinite(float f) => (PortableBitConverter.SingleToUInt32Bits(f) & 0x7F800000U) != 0x7F800000U;
}

internal static class DoubleBits
{
    public static bool IsFinite(double d) => (PortableBitConverter.DoubleToUInt64Bits(d) & 0x7FF0000000000000UL) != 0x7FF0000000000000UL;
}

internal static class DecimalBits
{
    public static decimal Abs(decimal value) => Math.Abs(value);
    public static decimal Max(decimal x, decimal y) => Math.Max(x, y);
    public static decimal Min(decimal x, decimal y) => Math.Min(x, y);
}
