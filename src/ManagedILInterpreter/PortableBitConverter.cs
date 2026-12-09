using System;

namespace ManagedILInterpreter;

internal static class PortableBitConverter
{
    public static long DoubleToInt64Bits(double value) => BitConverter.DoubleToInt64Bits(value);
    public static ulong DoubleToUInt64Bits(double value) => unchecked((ulong)BitConverter.DoubleToInt64Bits(value));
    public static double Int64BitsToDouble(long value) => BitConverter.Int64BitsToDouble(value);
    public static double UInt64BitsToDouble(ulong value) => BitConverter.Int64BitsToDouble(unchecked((long)value));
    public static unsafe int SingleToInt32Bits(float value) => *(int*)&value;
    public static unsafe float Int32BitsToSingle(int value) => *(float*)&value;
    public static uint SingleToUInt32Bits(float value) => unchecked((uint)SingleToInt32Bits(value));
    public static float UInt32BitsToSingle(uint value) => Int32BitsToSingle(unchecked((int)value));
    public static short HalfToInt16Bits(PortableHalf value) => unchecked((short)value.Bits);
    public static ushort HalfToUInt16Bits(PortableHalf value) => value.Bits;
    public static PortableHalf Int16BitsToHalf(short value) => PortableHalf.FromBits(unchecked((ushort)value));
    public static PortableHalf UInt16BitsToHalf(ushort value) => PortableHalf.FromBits(value);

    public static byte[] GetBytes(PortableHalf value) => BitConverter.GetBytes(value.Bits);
    public static byte[] GetBytes(PortableInt128 value) => GetWideBytes(value.High, value.Low);
    public static byte[] GetBytes(PortableUInt128 value) => GetWideBytes(value.High, value.Low);

    public static PortableHalf ToHalf(byte[] value, int startIndex)
    {
        Validate(value, startIndex, 2);
        return PortableHalf.FromBits(BitConverter.ToUInt16(value, startIndex));
    }

    public static PortableInt128 ToInt128(byte[] value, int startIndex)
    {
        var (upper, lower) = ReadWide(value, startIndex);
        return new(upper, lower);
    }

    public static PortableUInt128 ToUInt128(byte[] value, int startIndex)
    {
        var (upper, lower) = ReadWide(value, startIndex);
        return new(upper, lower);
    }

    private static byte[] GetWideBytes(ulong upper, ulong lower)
    {
        byte[] result = new byte[16];
        int bottomWord = BitConverter.IsLittleEndian ? 0 : 8;
        int topWord = 8 - bottomWord;
        for (int i = 0; i < 8; i++)
        {
            int offset = BitConverter.IsLittleEndian ? i : 7 - i;
            int shift = 8 * i;
            result[bottomWord + offset] = unchecked((byte)(lower >> shift));
            result[topWord + offset] = unchecked((byte)(upper >> shift));
        }

        return result;
    }

    private static (ulong Upper, ulong Lower) ReadWide(byte[] value, int startIndex)
    {
        Validate(value, startIndex, 16);
        ulong first = BitConverter.ToUInt64(value, startIndex);
        ulong second = BitConverter.ToUInt64(value, startIndex + 8);
        return BitConverter.IsLittleEndian ? (second, first) : (first, second);
    }

    private static void Validate(byte[] value, int startIndex, int length)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        if ((uint)startIndex >= (uint)value.Length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        if (value.Length - startIndex < length)
            throw new ArgumentException("The array plus offset is too small for the requested operation.", nameof(value));
    }
}
