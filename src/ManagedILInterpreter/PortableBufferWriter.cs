using System;
using System.Buffers;

namespace ManagedILInterpreter;

internal sealed class PortableBufferWriter : IBufferWriter<byte>
{
    private byte[] buffer = Array.Empty<byte>();
    internal int WrittenCount { get; private set; }
    internal ReadOnlySpan<byte> WrittenSpan => buffer.AsSpan(0, WrittenCount);

    public void Advance(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count > buffer.Length - WrittenCount) throw new InvalidOperationException("Advance exceeds buffer capacity.");
        WrittenCount += count;
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
        sizeHint = Math.Max(1, sizeHint);
        if (sizeHint > buffer.Length - WrittenCount)
        {
            int growth = Math.Max(sizeHint, Math.Max(256, buffer.Length));
            Array.Resize(ref buffer, checked(buffer.Length + growth));
        }
        return buffer.AsMemory(WrittenCount);
    }
}
