using System;
using System.Buffers;
using System.IO;

namespace ManagedILInterpreter;

internal static class PortableHostIO
{
    internal static int Read(Stream stream, Span<byte> buffer)
    {
        byte[] bytes = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            int read = stream.Read(bytes, 0, buffer.Length);
            bytes.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    internal static void Write(Stream stream, ReadOnlySpan<byte> buffer)
    {
        byte[] bytes = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            buffer.CopyTo(bytes);
            stream.Write(bytes, 0, buffer.Length);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    internal static void ValidateBufferArguments(byte[] buffer, int offset, int count)
    {
        if (buffer is null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count > buffer.Length - offset) throw new ArgumentException("Offset and count exceed buffer length.");
    }
}
