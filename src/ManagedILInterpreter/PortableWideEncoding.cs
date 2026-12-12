using System;
using System.Buffers.Binary;

namespace ManagedILInterpreter;

internal static class PortableWideEncoding
{
    internal const int Width = 16;

    internal static bool TryRead(ReadOnlySpan<byte> bytes, bool big, bool sourceUnsigned, bool targetSigned,
        out ulong high, out ulong low)
    {
        high = low = 0;
        if (bytes.IsEmpty)
            return true;

        bool negative = !sourceUnsigned && (bytes[big ? 0 : bytes.Length - 1] & 0x80) != 0;
        if (negative && !targetSigned)
            return false;
        int consumed = Math.Min(bytes.Length, Width);
        byte signByte = negative ? (byte)255 : (byte)0;
        for (int i = consumed; i < bytes.Length; i++)
            if (bytes[big ? bytes.Length - 1 - i : i] != signByte)
                return false;

        ulong upper = negative ? ulong.MaxValue : 0;
        ulong lower = upper;
        for (int i = 0; i < consumed; i++)
        {
            int shift = (i & 7) * 8;
            var b = (ulong)bytes[big ? bytes.Length - 1 - i : i];
            if (i < 8)
                lower = (lower & ~(255UL << shift)) | (b << shift);
            else
                upper = (upper & ~(255UL << shift)) | (b << shift);
        }

        if (targetSigned && (unchecked((long)upper) < 0) != negative)
            return false;
        high = upper;
        low = lower;
        return true;
    }

    internal static bool TryWrite(Span<byte> bytes, ulong high, ulong low, bool big, out int written)
    {
        written = 0;
        if (bytes.Length < Width)
            return false;

        if (big)
        {
            BinaryPrimitives.WriteUInt64BigEndian(bytes, high);
            BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], low);
        }
        else
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, low);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], high);
        }

        written = Width;
        return true;
    }

    internal static int ShortestBitLength(ulong high, ulong low, bool signed)
    {
        bool negative = signed && unchecked((long)high) < 0;
        var word = negative ? new PortableWideWord(~high, ~low) : new PortableWideWord(high, low);
        return (negative ? 129 : 128) - word.LeadingZeroCount;
    }
}
