using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ManagedILInterpreter.PortableScalar;

namespace ManagedILInterpreter;

internal static class PortableHostTextIO
{
#if NETSTANDARD2_0
    public static void Write(this Stream stream, ReadOnlySpan<byte> buffer) => PortableHostIO.Write(stream, buffer);

    public static void ReadExactly(this Stream stream, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int bytes = PortableHostIO.Read(stream, buffer);
            if (bytes == 0) throw new EndOfStreamException("Unable to read beyond the end of the stream.");
            buffer = buffer[bytes..];
        }
    }

    public static ValueTask<int> ReadAsync(this Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var part))
            return new ValueTask<int>(stream.ReadAsync(part.Array!, part.Offset, part.Count, cancellationToken));
        return ReadUnbackedAsync(stream, buffer, cancellationToken);
    }

    private static async ValueTask<int> ReadUnbackedAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            int n = await stream.ReadAsync(rented, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
            rented.AsMemory(0, n).CopyTo(buffer);
            return n;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    public static ValueTask WriteAsync(this Stream stream, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (MemoryMarshal.TryGetArray(buffer, out var part))
            return new ValueTask(stream.WriteAsync(part.Array!, part.Offset, part.Count, cancellationToken));
        return WriteUnbackedAsync(stream, buffer, cancellationToken);
    }

    private static async ValueTask WriteUnbackedAsync(Stream stream, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            buffer.CopyTo(rented);
            await stream.WriteAsync(rented, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    public static void Write(this TextWriter writer, ReadOnlySpan<char> buffer)
    {
        char[] rented = ArrayPool<char>.Shared.Rent(buffer.Length);
        try
        {
            buffer.CopyTo(rented);
            writer.Write(rented, 0, buffer.Length);
        }
        finally { ArrayPool<char>.Shared.Return(rented); }
    }

    public static unsafe string GetString(this Encoding encoding, ReadOnlySpan<byte> bytes)
    {
        byte dummy = 0;
        fixed (byte* p = bytes) return encoding.GetString(p == null ? &dummy : p, bytes.Length);
    }

    public static unsafe int GetBytes(this Encoding encoding, ReadOnlySpan<char> chars, Span<byte> bytes)
    {
        char dummyChar = '\0';
        byte dummyByte = 0;
        fixed (char* s = chars)
        fixed (byte* d = bytes)
            return encoding.GetBytes(s == null ? &dummyChar : s, chars.Length, d == null ? &dummyByte : d, bytes.Length);
    }

    public static unsafe int GetChars(this Encoding encoding, ReadOnlySpan<byte> bytes, Span<char> chars)
    {
        char dummyChar = '\0';
        byte dummyByte = 0;
        fixed (byte* s = bytes)
        fixed (char* d = chars)
            return encoding.GetChars(s == null ? &dummyByte : s, bytes.Length, d == null ? &dummyChar : d, chars.Length);
    }

    public static unsafe void Convert(this Encoder encoder, ReadOnlySpan<char> chars, Span<byte> bytes, bool flush,
        out int charsUsed, out int bytesUsed, out bool completed)
    {
        char dummyChar = '\0';
        byte dummyByte = 0;
        fixed (char* s = chars)
        fixed (byte* d = bytes)
            encoder.Convert(s == null ? &dummyChar : s, chars.Length, d == null ? &dummyByte : d, bytes.Length, flush, out charsUsed, out bytesUsed, out completed);
    }

    public static unsafe void Convert(this Decoder decoder, ReadOnlySpan<byte> bytes, Span<char> chars, bool flush,
        out int bytesUsed, out int charsUsed, out bool completed)
    {
        char dummyChar = '\0';
        byte dummyByte = 0;
        fixed (byte* s = bytes)
        fixed (char* d = chars)
            decoder.Convert(s == null ? &dummyByte : s, bytes.Length, d == null ? &dummyChar : d, chars.Length, flush, out bytesUsed, out charsUsed, out completed);
    }

    public static bool TryWriteBytes(this Guid guid, Span<byte> destination)
    {
        if (destination.Length < 16) return false;
        guid.ToByteArray().AsSpan().CopyTo(destination);
        return true;
    }
#endif

    public static ReadOnlySpan<byte> Preamble(Encoding encoding)
    {
#if NETSTANDARD2_0
        return encoding.GetPreamble();
#else
        return encoding.Preamble;
#endif
    }

    public static Encoding Latin1
    {
        get
        {
#if NETSTANDARD2_0
            return Encoding.GetEncoding(28591);
#else
            return Encoding.Latin1;
#endif
        }
    }

    public static ValueTask FromCanceled(CancellationToken cancellationToken) =>
        new(Task.FromCanceled(cancellationToken));
    public static ValueTask<T> FromCanceled<T>(CancellationToken cancellationToken) =>
        new(Task.FromCanceled<T>(cancellationToken));

    public static Guid NewGuid(ReadOnlySpan<byte> bytes, bool bigEndian = false)
    {
#if NETSTANDARD2_0
        if (bytes.Length != 16) throw new ArgumentException("Byte array for Guid must be exactly 16 bytes long.", "b");
        return new Guid(
            bigEndian ? BinaryPrimitives.ReadInt32BigEndian(bytes) : BinaryPrimitives.ReadInt32LittleEndian(bytes),
            bigEndian ? BinaryPrimitives.ReadInt16BigEndian(bytes[4..]) : BinaryPrimitives.ReadInt16LittleEndian(bytes[4..]),
            bigEndian ? BinaryPrimitives.ReadInt16BigEndian(bytes[6..]) : BinaryPrimitives.ReadInt16LittleEndian(bytes[6..]),
            bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15]);
#else
        return new Guid(bytes, bigEndian);
#endif
    }

    public static byte[] GuidBytes(Guid guid, bool bigEndian)
    {
#if NETSTANDARD2_0
        return GuidBits.ToByteArray_Instance(guid, bigEndian);
#else
        return guid.ToByteArray(bigEndian);
#endif
    }

    public static int Read7BitInt(BinaryReader reader)
    {
#if NETSTANDARD2_0
        uint result = 0;
        for (int shift = 0; shift < 28; shift += 7)
        {
            uint b = reader.ReadByte();
            result |= (b & 0x7Fu) << shift;
            if (b <= 0x7F) return unchecked((int)result);
        }
        uint last = reader.ReadByte();
        if (last > 0xF) throw new FormatException("Too many bytes in what should have been a 7-bit encoded integer.");
        return unchecked((int)(result | (last << 28)));
#else
        return reader.Read7BitEncodedInt();
#endif
    }

    public static long Read7BitInt64(BinaryReader reader)
    {
#if NETSTANDARD2_0
        ulong result = 0;
        for (int shift = 0; shift < 63; shift += 7)
        {
            ulong b = reader.ReadByte();
            result |= (b & 0x7Fu) << shift;
            if (b <= 0x7F) return unchecked((long)result);
        }
        ulong last = reader.ReadByte();
        if (last > 1) throw new FormatException("Too many bytes in what should have been a 7-bit encoded integer.");
        return unchecked((long)(result | (last << 63)));
#else
        return reader.Read7BitEncodedInt64();
#endif
    }

    public static void Write7BitInt(BinaryWriter writer, int value)
    {
#if NETSTANDARD2_0
        Write7BitUnsigned(writer, unchecked((uint)value));
#else
        writer.Write7BitEncodedInt(value);
#endif
    }

    public static void Write7BitInt64(BinaryWriter writer, long value)
    {
#if NETSTANDARD2_0
        Write7BitUnsigned(writer, unchecked((ulong)value));
#else
        writer.Write7BitEncodedInt64(value);
#endif
    }

    private static void Write7BitUnsigned(BinaryWriter writer, ulong value)
    {
        while (value >= 0x80)
        {
            writer.Write((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        writer.Write((byte)value);
    }
}
